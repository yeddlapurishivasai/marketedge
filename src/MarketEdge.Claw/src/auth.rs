use std::{env, error::Error, fmt, net::IpAddr, time::Duration};

use base64::{Engine, engine::general_purpose::URL_SAFE_NO_PAD};
use reqwest::{Client, Response, StatusCode, Url, redirect::Policy};
use serde::{Deserialize, de::DeserializeOwned};
use tokio::{sync::Mutex, time::Instant};
use uuid::Uuid;

mod candle;
mod aca_planner;
mod federated;
mod planning_run;
mod schedule;

pub(crate) use federated::guard_federated_command;

const IMDS: &str = "http://169.254.169.254/metadata/identity/oauth2/token";
const TOKEN_BYTES: usize = 32 * 1024;
const RESPONSE_BYTES: usize = 8 * 1024 * 1024;
const HTTP_TIMEOUT: Duration = Duration::from_secs(10);
const PLANNING_TIMEOUT: Duration = Duration::from_secs(25);

#[derive(Debug)]
pub(crate) enum ApiError {
    Configuration(&'static str),
    Transport(&'static str),
    Status(&'static str, StatusCode),
    Body(&'static str),
    CandleProblem(&'static str),
    PaperProblem(StatusCode, &'static str),
}

impl fmt::Display for ApiError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            Self::Configuration(value) => write!(f, "invalid or missing configuration: {value}"),
            Self::Transport(action) => write!(f, "{action}: HTTP transport failed"),
            Self::Status(action, status) => write!(f, "{action}: HTTP {status}"),
            Self::Body(action) => write!(f, "{action}: invalid or oversized response"),
            Self::CandleProblem(code) => f.write_str(code),
            Self::PaperProblem(status, code) => {
                write!(f, "manual-paper-run: HTTP {status}: {code}")
            }
        }
    }
}

impl Error for ApiError {}

pub(crate) fn isolated_http() -> Result<Client, ApiError> {
    Client::builder()
        .redirect(Policy::none())
        .retry(reqwest::retry::never())
        .no_proxy()
        .connect_timeout(Duration::from_secs(3))
        .timeout(HTTP_TIMEOUT)
        .build()
        .map_err(|_| ApiError::Configuration("HTTP client"))
}

fn configured(name: &'static str) -> Result<String, ApiError> {
    env::var(name)
        .ok()
        .filter(|value| !value.trim().is_empty())
        .ok_or(ApiError::Configuration(name))
}

fn configured_uuid(name: &'static str) -> Result<Uuid, ApiError> {
    parse_uuid(&configured(name)?).ok_or(ApiError::Configuration(name))
}

fn entra_token_endpoint(tenant: Uuid) -> Url {
    Url::parse(&format!(
        "https://login.microsoftonline.com/{tenant}/oauth2/v2.0/token"
    ))
    .expect("fixed Entra endpoint")
}

pub(crate) fn parse_uuid(value: &str) -> Option<Uuid> {
    (value.len() == 36)
        .then(|| Uuid::try_parse(value).ok())
        .flatten()
        .filter(|id| !id.is_nil())
}

fn parse_base(value: &str) -> Result<Url, ApiError> {
    let invalid = ApiError::Configuration("MARKETEDGE_PAPER_API_BASE (expected an HTTP(S) origin)");
    let url =
        Url::parse(value).map_err(|_| ApiError::Configuration("MARKETEDGE_PAPER_API_BASE"))?;
    let Some(host) = url.host_str() else {
        return Err(invalid);
    };
    let loopback = host == "localhost"
        || host
            .trim_matches(['[', ']'])
            .parse::<IpAddr>()
            .is_ok_and(|ip| ip.is_loopback());
    if !(url.scheme() == "https" || url.scheme() == "http" && loopback)
        || !url.username().is_empty()
        || url.password().is_some()
        || url.path() != "/"
        || url.query().is_some()
        || url.fragment().is_some()
    {
        return Err(invalid);
    }
    Ok(url)
}

enum Credentials {
    Secret {
        token_endpoint: Url,
        client_id: Uuid,
        secret: String,
    },
    ManagedIdentity {
        client_id: Option<Uuid>,
    },
    AcaFederated(federated::Federation),
    AcaPlanner(aca_planner::Identity),
}

#[derive(Clone, Copy)]
pub(crate) enum Access {
    Plan,
    Execute,
    Observe,
    Positions,
}

#[derive(Clone, Copy, PartialEq, Eq)]
pub(crate) enum Purpose {
    General,
    ScheduleDispatch,
    ScheduleStatus,
}

struct CachedToken {
    bearer: String,
    refresh_after: Instant,
}

#[derive(Deserialize)]
struct TokenResponse {
    access_token: String,
    token_type: String,
    expires_in: Lifetime,
}

#[derive(Deserialize)]
#[serde(untagged)]
enum Lifetime {
    Seconds(u64),
    Text(String),
}

impl Lifetime {
    fn seconds(self) -> Option<u64> {
        match self {
            Self::Seconds(n) => Some(n),
            Self::Text(s) => s.parse().ok(),
        }
    }
}

fn jwt_claims<T: DeserializeOwned>(bearer: &str) -> Option<T> {
    let mut parts = bearer.split('.');
    let (Some(header), Some(payload), Some(signature), None) =
        (parts.next(), parts.next(), parts.next(), parts.next())
    else {
        return None;
    };
    if header.is_empty() || signature.is_empty() {
        return None;
    }
    serde_json::from_slice(&URL_SAFE_NO_PAD.decode(payload).ok()?).ok()
}

fn valid_bearer(token_type: &str, token: &str) -> bool {
    token_type.eq_ignore_ascii_case("bearer")
        && !token.is_empty()
        && token
            .bytes()
            .all(|b| b.is_ascii_alphanumeric() || b"-_.~+/=".contains(&b))
}

pub(crate) struct ApiClient {
    http: Client,
    portfolio: Uuid,
    base: Url,
    resource: String,
    credentials: Credentials,
    token: Mutex<Option<CachedToken>>,
    access: Access,
    purpose: Purpose,
    schedule_job: Option<Uuid>,
    pub(crate) watchlist_run: Option<Uuid>,
}

impl ApiClient {
    pub(crate) fn from_env(access: Access) -> Result<Self, ApiError> {
        Self::from_env_for(access, Purpose::General)
    }

    pub(crate) fn from_env_for(access: Access, purpose: Purpose) -> Result<Self, ApiError> {
        let (mode, client_id, secret) = match access {
            Access::Plan => (
                "MARKETEDGE_PAPER_PLAN_AUTH",
                "MARKETEDGE_PAPER_PLAN_CLIENT_ID",
                "MARKETEDGE_PAPER_PLAN_CLIENT_SECRET",
            ),
            Access::Execute | Access::Observe => (
                "MARKETEDGE_PAPER_EXEC_AUTH",
                "MARKETEDGE_PAPER_EXEC_CLIENT_ID",
                "MARKETEDGE_PAPER_EXEC_CLIENT_SECRET",
            ),
            Access::Positions => (
                "MARKETEDGE_PAPER_POSITIONS_AUTH",
                "MARKETEDGE_PAPER_POSITIONS_CLIENT_ID",
                "MARKETEDGE_PAPER_POSITIONS_CLIENT_SECRET",
            ),
        };
        let base = parse_base(&configured("MARKETEDGE_PAPER_API_BASE")?)?;
        let portfolio = configured_uuid("MARKETEDGE_PAPER_PORTFOLIO_ID")?;
        let resource = format!("api://{}", configured_uuid("MARKETEDGE_PAPER_API_APP_ID")?);
        let credentials = match configured(mode)?.as_str() {
            "client-secret" => {
                let tenant = configured_uuid("MARKETEDGE_PAPER_TENANT_ID")?;
                Credentials::Secret {
                    token_endpoint: entra_token_endpoint(tenant),
                    client_id: configured_uuid(client_id)?,
                    secret: configured(secret)?,
                }
            }
            "managed-identity" => Credentials::ManagedIdentity {
                client_id: match env::var(client_id) {
                    Ok(value) => {
                        Some(parse_uuid(&value).ok_or(ApiError::Configuration(client_id))?)
                    }
                    // The position tools must never fall back to a shared host identity.
                    Err(env::VarError::NotPresent) if !matches!(access, Access::Positions) => None,
                    Err(_) => return Err(ApiError::Configuration(client_id)),
                },
            },
            "aca-federated" => {
                if purpose != Purpose::ScheduleStatus {
                    return Err(federated::STATUS_ONLY);
                }
                Credentials::AcaFederated(federated::Federation::from_env(
                    access, &base, &resource, client_id, secret,
                )?)
            }
            "aca-planner-identity" => Credentials::AcaPlanner(aca_planner::Identity::from_env(
                access, purpose, &base, &resource, portfolio,
            )?),
            _ => return Err(ApiError::Configuration(mode)),
        };
        Ok(Self {
            http: isolated_http()?,
            portfolio,
            base,
            resource,
            credentials,
            token: Mutex::new(None),
            access,
            purpose,
            schedule_job: None,
            watchlist_run: None,
        })
    }

    pub(crate) fn portfolio(&self) -> Uuid {
        self.portfolio
    }

    #[cfg(test)]
    pub(crate) fn mock(base: Url, portfolio: Uuid, access: Access) -> Self {
        Self {
            http: isolated_http().unwrap(),
            portfolio,
            resource: "api://11111111-2222-4333-8444-555555555555".into(),
            credentials: Credentials::Secret {
                token_endpoint: base.join("/token").unwrap(),
                client_id: Uuid::from_u128(123),
                secret: "mock-secret".into(),
            },
            base,
            token: Mutex::new(None),
            access,
            purpose: Purpose::General,
            schedule_job: None,
            watchlist_run: None,
        }
    }

    async fn token_request(&self) -> Result<reqwest::RequestBuilder, ApiError> {
        Ok(match &self.credentials {
            Credentials::Secret {
                token_endpoint,
                client_id,
                secret,
            } => self.http.post(token_endpoint.clone()).form(&[
                ("grant_type", "client_credentials"),
                ("client_id", &client_id.to_string()),
                ("client_secret", secret.as_str()),
                ("scope", &format!("{}/.default", self.resource)),
            ]),
            Credentials::ManagedIdentity { client_id } => {
                let mut request = self
                    .http
                    .get(IMDS)
                    .header("Metadata", "true")
                    .query(&[("api-version", "2018-02-01"), ("resource", &self.resource)]);
                if let Some(id) = client_id {
                    request = request.query(&[("client_id", id)]);
                }
                request
            }
            Credentials::AcaFederated(federation) => {
                federation.exchange_request(&self.http).await?
            }
            Credentials::AcaPlanner(identity) => identity.request(&self.http, &self.resource),
        })
    }

    async fn bearer(
        &self,
        method: reqwest::Method,
        action: &'static str,
    ) -> Result<String, ApiError> {
        // Check before the cache as well as before either credential leaves the process.
        if matches!(self.credentials, Credentials::AcaFederated(_))
            && !(self.purpose == Purpose::ScheduleStatus
                && self.schedule_job.is_none()
                && method == reqwest::Method::GET
                && matches!(
                    (self.access, action),
                    (Access::Plan, "schedule/planner" | "calendar")
                        | (Access::Execute, "schedule/executor" | "state")
                ))
        {
            return Err(federated::STATUS_ONLY);
        }
        let mut token = self.token.lock().await;
        if let Some(cached) = token
            .as_ref()
            .filter(|token| Instant::now() < token.refresh_after)
        {
            return Ok(cached.bearer.clone());
        }

        let response = self
            .token_request()
            .await?
            .send()
            .await
            .map_err(|_| ApiError::Transport("Entra token"))?;
        let fresh = self.read_token(response).await?;
        let bearer = fresh.bearer.clone();
        *token = Some(fresh);
        Ok(bearer)
    }

    async fn read_token(&self, response: Response) -> Result<CachedToken, ApiError> {
        if matches!(self.credentials, Credentials::AcaPlanner(_)) {
            return aca_planner::read_token(response).await;
        }
        const ACTION: &str = "Entra token";
        let response: TokenResponse = json_body(response, ACTION, TOKEN_BYTES).await?;
        let lifetime = response
            .expires_in
            .seconds()
            .filter(|n| *n > 0)
            .ok_or(ApiError::Body(ACTION))?;
        if !valid_bearer(&response.token_type, &response.access_token) {
            return Err(ApiError::Body(ACTION));
        }
        let bearer = response.access_token;
        if self.purpose != Purpose::General {
            self.check_schedule_identity(&bearer)?;
        }
        Ok(CachedToken {
            bearer,
            refresh_after: Instant::now()
                + Duration::from_secs(lifetime.min(3_600).saturating_sub(60)),
        })
    }

    fn url(&self, action: &'static str) -> Url {
        let mut url = self.base.clone();
        url.set_path(&format!(
            "/api/portfolios/{}/agent/{action}",
            self.portfolio
        ));
        url
    }

    fn api_timeout(&self) -> Duration {
        match self.access {
            Access::Plan => PLANNING_TIMEOUT,
            Access::Execute | Access::Observe | Access::Positions => HTTP_TIMEOUT,
        }
    }

    async fn get<T: DeserializeOwned>(&self, action: &'static str) -> Result<T, ApiError> {
        self.get_with_session(action, None).await
    }

    fn scoped_url(&self, action: &'static str, session: Option<chrono::NaiveDate>) -> Url {
        let mut url = self.url(action);
        if let Some(day) = session {
            url.query_pairs_mut()
                .append_pair("scheduledSession", &day.to_string());
        }
        url
    }

    async fn get_with_session<T: DeserializeOwned>(
        &self,
        action: &'static str,
        session: Option<chrono::NaiveDate>,
    ) -> Result<T, ApiError> {
        let response = self
            .get_response(action, self.scoped_url(action, session))
            .await?;
        json_body(response, action, RESPONSE_BYTES).await
    }

    async fn get_response(&self, action: &'static str, url: Url) -> Result<Response, ApiError> {
        let bearer = self.bearer(reqwest::Method::GET, action).await?;
        let request = self
            .http
            .get(url)
            .timeout(self.api_timeout())
            .header(reqwest::header::CACHE_CONTROL, "no-cache")
            .bearer_auth(&bearer);
        let response = self
            .schedule_guard(request)
            .send()
            .await
            .map_err(|_| ApiError::Transport(action))?;
        if response.status() == StatusCode::UNAUTHORIZED {
            self.expire(&bearer).await;
        }
        Ok(response)
    }

    async fn post_response(
        &self,
        action: &'static str,
        body: &impl serde::Serialize,
    ) -> Result<Response, ApiError> {
        self.post_with_session(action, body, None).await
    }

    async fn post_with_session(
        &self,
        action: &'static str,
        body: &impl serde::Serialize,
        session: Option<chrono::NaiveDate>,
    ) -> Result<Response, ApiError> {
        self.post_optional_body(action, Some(body), session).await
    }

    async fn post_optional_body(
        &self,
        action: &'static str,
        body: Option<&impl serde::Serialize>,
        session: Option<chrono::NaiveDate>,
    ) -> Result<Response, ApiError> {
        self.post_at(action, self.scoped_url(action, session), body)
            .await
    }

    async fn post_at(
        &self,
        action: &'static str,
        url: Url,
        body: Option<&impl serde::Serialize>,
    ) -> Result<Response, ApiError> {
        let bearer = self.bearer(reqwest::Method::POST, action).await?;
        let request = self
            .http
            .post(url)
            .timeout(if action == "telegram/watchlist" {
                Duration::from_secs(120)
            } else {
                self.api_timeout()
            })
            .bearer_auth(&bearer);
        let request = self.schedule_guard(request);
        let request = if let Some(b) = body {
            request.json(b)
        } else {
            request
        };
        let response = request
            .send()
            .await
            .map_err(|_| ApiError::Transport(action))?;
        if response.status() == StatusCode::UNAUTHORIZED {
            self.expire(&bearer).await;
        }
        Ok(response)
    }

    async fn expire(&self, bearer: &str) {
        let mut token = self.token.lock().await;
        if token.as_ref().is_some_and(|cached| cached.bearer == bearer) {
            *token = None;
        }
    }

    pub(crate) async fn state<T: DeserializeOwned>(&self) -> Result<T, ApiError> {
        if !matches!(self.access, Access::Execute | Access::Observe) {
            return Err(ApiError::Configuration("execution credential required"));
        }
        self.get("state").await
    }

    pub(crate) async fn tick(
        &self,
        body: &impl serde::Serialize,
    ) -> Result<serde_json::Value, ApiError> {
        if !matches!(self.access, Access::Execute) {
            return Err(ApiError::Configuration("execution credential required"));
        }
        let response = self.post_response("tick", body).await?;
        json_body(response, "tick", RESPONSE_BYTES).await
    }

    pub(crate) async fn position_action(
        &self,
        body: &impl serde::Serialize,
    ) -> Result<serde_json::Value, ApiError> {
        if !matches!(self.access, Access::Positions) {
            return Err(ApiError::Configuration(
                "positions execution credential required",
            ));
        }
        let action = "position-actions";
        let response = self.post_response(action, body).await?;
        json_body(response, action, RESPONSE_BYTES).await
    }
}

fn status(response: &Response, action: &'static str) -> Result<(), ApiError> {
    let status = response.status();
    if status.is_success() {
        Ok(())
    } else {
        Err(ApiError::Status(action, status))
    }
}

async fn json_body<T: DeserializeOwned>(
    response: Response,
    action: &'static str,
    limit: usize,
) -> Result<T, ApiError> {
    status(&response, action)?;
    bounded_json(response, action, limit).await
}

async fn bounded_json<T: DeserializeOwned>(
    mut response: Response,
    action: &'static str,
    limit: usize,
) -> Result<T, ApiError> {
    if response
        .content_length()
        .is_some_and(|len| len > limit as u64)
    {
        return Err(ApiError::Body(action));
    }
    let mut bytes = Vec::new();
    while let Some(chunk) = response
        .chunk()
        .await
        .map_err(|_| ApiError::Transport(action))?
    {
        if bytes.len().saturating_add(chunk.len()) > limit {
            return Err(ApiError::Body(action));
        }
        bytes.extend(chunk);
    }
    serde_json::from_slice(&bytes).map_err(|_| ApiError::Body(action))
}

#[cfg(test)]
pub(crate) mod mock {
    use std::sync::{Arc, Mutex};

    use serde_json::json;
    use tokio::{
        io::{AsyncBufReadExt, AsyncReadExt, AsyncWriteExt, BufReader},
        net::TcpListener,
        task::JoinHandle,
    };

    use super::*;

    #[derive(Debug)]
    pub(crate) struct Request {
        pub(crate) line: String,
        pub(crate) headers: String,
        pub(crate) body: String,
    }

    pub(crate) struct Server {
        pub(crate) base: Url,
        pub(crate) received: Arc<Mutex<Vec<Request>>>,
        task: JoinHandle<()>,
    }

    impl Drop for Server {
        fn drop(&mut self) {
            self.task.abort();
        }
    }

    pub(crate) async fn server(
        respond: impl FnMut(&Request) -> (u16, String, String) + Send + 'static,
    ) -> Server {
        server_with_token("mock-token".into(), respond).await
    }

    pub(crate) async fn server_with_token(
        bearer: String,
        mut respond: impl FnMut(&Request) -> (u16, String, String) + Send + 'static,
    ) -> Server {
        let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
        let base = Url::parse(&format!("http://{}", listener.local_addr().unwrap())).unwrap();
        let received = Arc::new(Mutex::new(Vec::new()));
        let log = Arc::clone(&received);
        let task = tokio::spawn(async move {
            loop {
                let (stream, _) = listener.accept().await.unwrap();
                let mut stream = BufReader::new(stream);
                let mut line = String::new();
                assert_ne!(stream.read_line(&mut line).await.unwrap(), 0);
                let mut headers = String::new();
                let mut length = 0;
                loop {
                    let mut line = String::new();
                    assert_ne!(stream.read_line(&mut line).await.unwrap(), 0);
                    if line == "\r\n" {
                        break;
                    }
                    if let Some(value) = line.to_ascii_lowercase().strip_prefix("content-length:") {
                        length = value.trim().parse().unwrap();
                    }
                    headers.push_str(&line);
                }
                let mut body = vec![0; length];
                stream.read_exact(&mut body).await.unwrap();
                let request = Request {
                    line: line.trim_end().into(),
                    headers,
                    body: String::from_utf8(body).unwrap(),
                };
                let (status, extra, body) = if request.line == "POST /token HTTP/1.1" {
                    (
                        200,
                        String::new(),
                        json!({
                            "token_type": "Bearer", "access_token": bearer, "expires_in": "3600"
                        })
                        .to_string(),
                    )
                } else {
                    respond(&request)
                };
                log.lock().unwrap().push(request);
                stream
                    .get_mut()
                    .write_all(
                        format!(
                            "HTTP/1.1 {status} Mock\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n{extra}\r\n{body}",
                            body.len(),
                        )
                        .as_bytes(),
                    )
                    .await
                    .unwrap();
            }
        });
        Server {
            base,
            received,
            task,
        }
    }

    #[test]
    fn origin_does_not_allow_plain_remote_or_user_controlled_path() {
        assert!(parse_base("https://paper.example.test").is_ok());
        assert!(parse_base("http://127.0.0.1:5062").is_ok());
        for invalid in [
            "http://paper.example.test",
            "https://user@paper.example.test",
            "https://paper.example.test/api/other",
            "https://paper.example.test/?tenant=other",
            "https://paper.example.test/#other",
            "file:///proof",
        ] {
            assert!(parse_base(invalid).is_err(), "{invalid}");
        }
    }

    #[tokio::test]
    async fn managed_identity_request_is_bound_to_imds_resource_and_optional_client_id() {
        let mut client = ApiClient::mock(
            parse_base("http://127.0.0.1:5062").unwrap(),
            Uuid::from_u128(42),
            Access::Execute,
        );
        for id in [None, Some(Uuid::from_u128(123))] {
            client.credentials = Credentials::ManagedIdentity { client_id: id };
            let request = client.token_request().await.unwrap().build().unwrap();
            assert_eq!(request.method(), reqwest::Method::GET);
            assert_eq!(request.headers()["Metadata"], "true");
            let mut url = request.url().clone();
            let query: std::collections::BTreeMap<_, _> = url.query_pairs().into_owned().collect();
            url.set_query(None);
            assert_eq!(url.as_str(), IMDS);
            assert_eq!(query["resource"], client.resource);
            assert_eq!(query["api-version"], "2018-02-01");
            assert_eq!(query.get("client_id").cloned(), id.map(|id| id.to_string()));
            assert_eq!(query.len(), if id.is_some() { 3 } else { 2 });
        }
    }

    #[test]
    fn bounded_token_scope_cached_and_bearer_never_follows_redirect() {
        crate::runtime().unwrap().block_on(async {
            let portfolio = Uuid::from_u128(42);
            let mock = server(move |request| {
                assert_eq!(
                    request.line,
                    format!("GET /api/portfolios/{portfolio}/agent/state HTTP/1.1")
                );
                (302, "Location: /unexpected\r\n".into(), String::new())
            })
            .await;
            let api = ApiClient::mock(mock.base.clone(), portfolio, Access::Execute);
            assert!(matches!(
                api.screen(None).await,
                Err(ApiError::Configuration("planning credential required"))
            ));

            for _ in 0..2 {
                assert!(matches!(
                    api.state::<serde_json::Value>().await,
                    Err(ApiError::Status("state", StatusCode::FOUND))
                ));
            }
            let calls = mock.received.lock().unwrap();
            assert_eq!(calls.len(), 3);
            assert!(calls[0].body.contains("grant_type=client_credentials"));
            assert!(
                calls[0]
                    .body
                    .contains("scope=api%3A%2F%2F11111111-2222-4333-8444-555555555555%2F.default")
            );
            assert!(!calls[0].headers.to_lowercase().contains("authorization:"));
            assert!(
                calls[1]
                    .headers
                    .contains("authorization: Bearer mock-token")
            );
        });
    }
}
