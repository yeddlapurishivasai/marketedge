use std::{env, time::Duration};

use reqwest::{Client, Url};
use serde::Deserialize;
use serde_json::{Value, json};

use super::{Error, Result};

// Standard short-context deployment only. Rates are integer micro-USD per token;
// cached input is deliberately charged at the full uncached rate in every bound.
pub(super) const MODEL: &str = "gpt-6-sol";
pub(super) const TARGET: u64 = 130_000;
pub(super) const HARD: u64 = 150_000;
const SHORT_CONTEXT: u64 = 64_000;
const FRAMING_RESERVE: u64 = 1_024;
pub(super) const FIRST_OUTPUT: u64 = 2_048;
pub(super) const FINAL_OUTPUT: u64 = 2_048;
const MAX_REPLY_BYTES: usize = 256 * 1024;

pub(super) struct Request {
    body: Vec<u8>,
    input: u64,
    output: u64,
}

impl Request {
    pub(super) fn new(instructions: &str, input: &str, output: u64) -> Result<Self> {
        Self::build(instructions, input, output, None)
    }

    pub(super) fn structured(instructions: &str, input: &str, output: u64, schema: Value) -> Result<Self> {
        Self::build(instructions, input, output, Some(schema))
    }

    fn build(instructions: &str, input: &str, output: u64, schema: Option<Value>) -> Result<Self> {
        let mut envelope = json!({
            "model":MODEL, "instructions":"", "input":"",
            "store":false, "truncation":"disabled", "reasoning":{"effort":"low"},
            "max_output_tokens":output
        });
        if let Some(schema) = schema {
            envelope["text"] = json!({"format":{"type":"json_schema","name":"watchlist_shortlist","strict":true,"schema":schema}});
        }
        // Tokenize both decoded message fields independently using the pinned
        // vocabulary embedded in the binary. JSON escaping is HTTP framing,
        // not extra input text. Bound ALL envelope fields by UTF-8 bytes plus
        // a separate fixed reserve for the supported plain-text model template.
        let bpe = tiktoken_rs::o200k_base_singleton();
        let bound = bpe.encode_ordinary(instructions).len() as u64
            + bpe.encode_ordinary(input).len() as u64
            + envelope.to_string().len() as u64
            + FRAMING_RESERVE;
        if bound + output > SHORT_CONTEXT {
            return Err(Error("short-context limit exceeded"));
        }
        envelope["instructions"] = json!(instructions);
        envelope["input"] = json!(input);
        let body =
            serde_json::to_vec(&envelope).map_err(|_| Error("cannot encode inference request"))?;
        Ok(Self {
            body,
            input: bound,
            output,
        })
    }

    pub(super) fn ceiling(&self) -> u64 {
        2 * self.input + 10 * self.output
    }
}

pub(super) struct Provider {
    http: Client,
    endpoint: Url,
    key: String,
}

impl Provider {
    pub(super) fn configured() -> Result<Self> {
        let var = |k| {
            env::var(k)
                .ok()
                .filter(|v| !v.trim().is_empty())
                .ok_or(Error(k))
        };
        if var("MARKETEDGE_FOUNDRY_MODEL")? != MODEL {
            return Err(Error("unsupported Foundry billing profile"));
        }
        let url = Self::endpoint(&var("MARKETEDGE_FOUNDRY_ENDPOINT")?)?;
        let key = var("MARKETEDGE_FOUNDRY_API_KEY")?;
        if !key.bytes().all(|b| b.is_ascii_graphic()) {
            return Err(Error("invalid MARKETEDGE_FOUNDRY_API_KEY"));
        }
        Ok(Self {
            http: crate::auth::isolated_http()?,
            endpoint: url,
            key,
        })
    }

    fn endpoint(s: &str) -> Result<Url> {
        let err = Error("expected an Azure Foundry HTTPS v1 Responses endpoint");
        let u = Url::parse(s).map_err(|_| err)?;
        let host = u.host_str().unwrap_or("");
        if u.scheme() != "https"
            || u.port().is_some()
            || !u.username().is_empty()
            || u.password().is_some()
            || u.query().is_some()
            || u.fragment().is_some()
            || u.path() != "/openai/v1/responses"
            || ![
                ".openai.azure.com",
                ".services.ai.azure.com",
                ".cognitiveservices.azure.com",
            ]
            .iter()
            .any(|suffix| {
                host.strip_suffix(suffix)
                    .is_some_and(|label| !label.is_empty() && !label.contains('.'))
            })
        {
            return Err(err);
        }
        Ok(u)
    }

    #[cfg(test)]
    pub(super) fn mock(endpoint: Url) -> Self {
        Self {
            http: crate::auth::isolated_http().unwrap(),
            endpoint,
            key: "fake-key".into(),
        }
    }

    pub(super) async fn infer(&self, run: uuid::Uuid, pass: u8, req: Request) -> Result<String> {
        // Emit the *bound* before sending. On timeout, ambiguous HTTP status or
        // process death the permanent server reservation still covers both calls.
        eprintln!(
            "watchlist_inference dispatch run={run} pass={pass} input_bound={} output_cap={} max_micro_usd={}",
            req.input,
            req.output,
            req.ceiling()
        );
        let mut r = self
            .http
            .post(self.endpoint.clone())
            .header("api-key", &self.key)
            .header("content-type", "application/json")
            .timeout(Duration::from_secs(120))
            .body(req.body)
            .send()
            .await
            .map_err(|_| Error("uncertain inference outcome; reservation retained"))?;
        if !r.status().is_success() {
            eprintln!("watchlist_inference refused run={run} pass={pass} http_status={}", r.status().as_u16());
            return Err(Error("inference refused; reservation retained"));
        }
        let mut bytes = Vec::new();
        while let Some(c) = r
            .chunk()
            .await
            .map_err(|_| Error("incomplete inference response"))?
        {
            if bytes.len().saturating_add(c.len()) > MAX_REPLY_BYTES {
                return Err(Error("oversized inference response"));
            }
            bytes.extend_from_slice(&c);
        }
        let resp: Response =
            serde_json::from_slice(&bytes).map_err(|_| Error("malformed inference response"))?;
        // max_output_tokens and usage.output_tokens both include hidden reasoning.
        if resp.usage.input_tokens == 0
            || resp.usage.output_tokens == 0
            || resp.usage.input_tokens > req.input
            || resp.usage.output_tokens > req.output
            || resp.model != MODEL
                && !resp.model.strip_prefix(MODEL).is_some_and(|v| {
                    v.strip_prefix('-').is_some_and(|date| {
                        chrono::NaiveDate::parse_from_str(date, "%Y-%m-%d").is_ok()
                    })
                })
        {
            return Err(Error(
                "unexpected inference model or usage; reservation retained",
            ));
        }
        eprintln!(
            "watchlist_inference metered run={run} pass={pass} input={} output_including_reasoning={} uncached_micro_usd={}",
            resp.usage.input_tokens,
            resp.usage.output_tokens,
            2 * resp.usage.input_tokens + 10 * resp.usage.output_tokens
        );
        resp.require_complete(pass, req.output)?;
        let mut text = None;
        for item in resp.output {
            match item["type"].as_str() {
                Some("reasoning") => continue,
                Some("message") if item["role"] == "assistant" && item["status"] == "completed" => {
                    if text.is_some() {
                        return Err(Error("multiple inference messages"));
                    }
                    let Some([part]) = item["content"].as_array().map(Vec::as_slice) else {
                        return Err(Error("unexpected inference content"));
                    };
                    if part["type"] != "output_text" {
                        return Err(Error("inference did not return plain text"));
                    }
                    text = Some(
                        part["text"]
                            .as_str()
                            .ok_or(Error("missing inference text"))?
                            .to_owned(),
                    );
                }
                _ => return Err(Error("unexpected inference output type")),
            }
        }
        text.ok_or(Error("no inference text"))
    }
}

#[derive(Deserialize)]
struct Response {
    model: String,
    status: String,
    error: Option<Value>,
    incomplete_details: Option<Value>,
    output: Vec<Value>,
    usage: Usage,
}

impl Response {
    fn require_complete(&self, pass: u8, output_cap: u64) -> Result<()> {
        if self.status == "completed" && self.error.is_none() {
            return Ok(());
        }
        // Only classify known codes. Provider error bodies and partial text must never reach chat.
        let detail = self
            .incomplete_details
            .as_ref()
            .and_then(|d| d["reason"].as_str());
        let screening = pass == 1;
        let reason = match (self.status.as_str(), detail) {
            ("incomplete", Some("content_filter")) if screening => {
                "Screening pass was stopped by the provider's content filter; no ranking returned. Session reservation retained."
            }
            ("incomplete", Some("content_filter")) => {
                "Chart review was stopped by the provider's content filter; no selection returned. Session reservation retained."
            }
            ("incomplete", Some("max_output_tokens")) => {
                if screening {
                    "Screening pass reached the output-token limit (including reasoning); no complete ranking. Session reservation retained."
                } else {
                    "Chart review reached the output-token limit (including reasoning); no complete selection. Session reservation retained."
                }
            }
            ("incomplete", None) if self.usage.output_tokens == output_cap => {
                if screening {
                    "Screening pass returned incomplete at its output-token limit; no complete ranking. Session reservation retained."
                } else {
                    "Chart review returned incomplete at its output-token limit; no complete selection. Session reservation retained."
                }
            }
            _ if screening => {
                "Foundry did not complete the screening pass; no ranking returned. Session reservation retained."
            }
            _ => {
                "Foundry did not complete chart review; no selection returned. Session reservation retained."
            }
        };
        Err(Error(reason))
    }
}

#[derive(Deserialize)]
struct Usage {
    input_tokens: u64,
    output_tokens: u64,
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn structured_schema_is_sent_and_included_in_the_uncached_cost_bound() {
        let schema = json!({"type":"object","properties":{"finalists":{"type":"array","items":{"type":"string"}}},
            "required":["finalists"],"additionalProperties":false});
        let plain = Request::new("Only JSON.", "Candidate data.", 100).unwrap();
        let structured = Request::structured("Only JSON.", "Candidate data.", 100, schema.clone()).unwrap();
        let wire: Value = serde_json::from_slice(&structured.body).unwrap();
        assert_eq!(wire["text"]["format"]["type"], "json_schema");
        assert_eq!(wire["text"]["format"]["strict"], true);
        assert_eq!(wire["text"]["format"]["schema"], schema);
        assert!(structured.ceiling() > plain.ceiling());
        assert_eq!(structured.output, plain.output);
    }

    #[test]
    fn token_bound_covers_both_decoded_text_fields_and_wire_template() {
        let bpe = tiktoken_rs::o200k_base_singleton();
        let instructions = "Compare ₹ and $ independently.\nOnly JSON.";
        let input = r#"{"date":"2099-12-03","note":"नमस्ते ₿\n\""}"#;
        let req = Request::new(instructions, input, 173).unwrap();
        let mut wire: Value = serde_json::from_slice(&req.body).unwrap();
        assert_eq!(wire["input"], input);
        assert_eq!(wire["instructions"], instructions);
        wire["input"] = json!("");
        wire["instructions"] = json!("");
        let texts = bpe.encode_ordinary(input).len() + bpe.encode_ordinary(instructions).len();
        assert_eq!(
            req.ceiling(),
            2 * (texts as u64 + wire.to_string().len() as u64 + FRAMING_RESERVE) + 10 * 173
        );
        assert!(req.input + req.output <= SHORT_CONTEXT);
    }

    #[test]
    fn credential_is_never_sent_to_account_suffix_lookalikes_or_nonstandard_routes() {
        assert!(Provider::endpoint("https://example.openai.azure.com/openai/v1/responses").is_ok());
        for s in [
            "https://example.openai.azure.com.attacker.test/openai/v1/responses",
            "https://example.openai.azure.com@attacker.test/openai/v1/responses",
            "http://example.openai.azure.com/openai/v1/responses",
            "https://example.openai.azure.com/openai/v1/responses?model=other",
            "https://example.openai.azure.com/openai/v1/chat/completions",
        ] {
            assert!(Provider::endpoint(s).is_err());
        }
    }
}
