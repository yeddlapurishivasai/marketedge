use super::*;
use reqwest::header::HeaderValue;
use uuid::uuid;

const CLIENT: Uuid = uuid!("18e724a5-3c08-466c-ba1e-f41eed1f2316");
const OBJECT: Uuid = uuid!("20ba1687-1326-4860-ba8f-f5658f832697");
const TENANT: Uuid = uuid!("d526fa6e-1799-4b62-b774-984a64102a2d");
const API: &str = "46dd4800-5daf-4625-a493-94607daeba42";
const RESOURCE: &str = "api://46dd4800-5daf-4625-a493-94607daeba42";
const PORTFOLIOS: [Uuid; 2] = [
    uuid!("0cc8d4e0-b32f-4008-a30c-49e0920f3e62"),
    uuid!("e415ea48-a5ab-4759-a004-95be7bfe63c8"),
];

pub(super) struct Identity {
    endpoint: Url,
    header: HeaderValue,
}

fn endpoint(value: &str) -> Result<Url, ApiError> {
    // ACA injects this exact localhost URL. Use numeric loopback, not DNS, for the identity header.
    federated::identity_endpoint(match value {
        "http://localhost:12356/msi/token" => "http://127.0.0.1:12356/msi/token",
        other => other,
    })
}

impl Identity {
    pub(super) fn from_env(
        access: Access,
        purpose: Purpose,
        base: &Url,
        resource: &str,
        portfolio: Uuid,
    ) -> Result<Self, ApiError> {
        if !matches!(access, Access::Plan)
            || purpose != Purpose::General
            || base.as_str() != "https://market-edge-dr-api-01.azurewebsites.net/"
            || resource != RESOURCE
            || !PORTFOLIOS.contains(&portfolio)
            || configured_uuid("MARKETEDGE_PAPER_TENANT_ID")? != TENANT
            || configured_uuid("MARKETEDGE_PAPER_PLAN_CLIENT_ID")? != CLIENT
            || env::var_os("MARKETEDGE_PAPER_PLAN_CLIENT_SECRET").is_some()
        {
            return Err(ApiError::Configuration(
                "bound ACA chat planner identity required",
            ));
        }
        let endpoint = endpoint(&configured("IDENTITY_ENDPOINT")?)?;
        let mut header = HeaderValue::from_str(&configured("IDENTITY_HEADER")?)
            .map_err(|_| ApiError::Configuration("IDENTITY_HEADER"))?;
        header.set_sensitive(true);
        Ok(Self { endpoint, header })
    }

    pub(super) fn request(&self, http: &Client, resource: &str) -> reqwest::RequestBuilder {
        http.get(self.endpoint.clone())
            .header("X-IDENTITY-HEADER", self.header.clone())
            .query(&[
                ("api-version", "2019-08-01"),
                ("resource", resource),
                ("client_id", &CLIENT.to_string()),
            ])
    }
}

#[derive(Deserialize)]
struct ResponseBody {
    access_token: String,
    token_type: String,
    expires_on: Lifetime,
    resource: Option<String>,
}

#[derive(Deserialize)]
struct Claims {
    aud: String,
    tid: Uuid,
    oid: Uuid,
    roles: Vec<String>,
    azp: Option<Uuid>,
    appid: Option<Uuid>,
    scp: Option<String>,
}

fn validate(r: ResponseBody, now: u64) -> Result<CachedToken, ApiError> {
    let invalid = || ApiError::Body("ACA chat planner token");
    let c: Claims = jwt_claims(&r.access_token).ok_or_else(invalid)?;
    let remaining = r
        .expires_on
        .seconds()
        .and_then(|n| n.checked_sub(now))
        .ok_or_else(invalid)?;
    if remaining <= 60
        || !valid_bearer(&r.token_type, &r.access_token)
        || r.resource
            .as_deref()
            .is_some_and(|s| s != RESOURCE && s != API)
        || ![API, RESOURCE].contains(&c.aud.as_str())
        || c.tid != TENANT
        || c.oid != OBJECT
        || c.appid.or(c.azp) != Some(CLIENT)
        || c.azp.is_some_and(|v| v != CLIENT)
        || c.scp.is_some()
        || c.roles.as_slice() != ["Portfolio.Plan"]
    {
        return Err(invalid());
    }
    Ok(CachedToken {
        bearer: r.access_token,
        refresh_after: Instant::now() + Duration::from_secs(remaining.min(3600) - 60),
    })
}

pub(super) async fn read_token(response: Response) -> Result<CachedToken, ApiError> {
    let body = json_body(response, "ACA chat planner token", TOKEN_BYTES).await?;
    validate(body, chrono::Utc::now().timestamp() as u64)
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn normalizes_only_the_platform_localhost_endpoint() {
        assert_eq!(endpoint("http://localhost:12356/msi/token").unwrap().as_str(),
                   "http://127.0.0.1:12356/msi/token");
        for value in ["http://localhost:80/msi/token", "http://localhost:12356/msi/token?x=1",
                      "http://localhost.example:12356/msi/token"] {
            assert!(endpoint(value).is_err());
        }
    }

    #[test]
    fn accepts_only_the_chat_planner_on_the_marketedge_audience() {
        let claims = json!({"aud":API, "tid":TENANT, "oid":OBJECT, "azp":CLIENT, "roles":["Portfolio.Plan"]});
        let make = |c: serde_json::Value| ResponseBody {
            access_token: format!("h.{}.s", URL_SAFE_NO_PAD.encode(c.to_string())),
            token_type: "Bearer".into(),
            resource: Some(RESOURCE.into()),
            expires_on: Lifetime::Text("1000".into()),
        };
        assert!(validate(make(claims.clone()), 1).is_ok());
        assert!(validate(make(claims.clone()), 1000).is_err());
        for (key, wrong) in [
            ("aud", json!("other")),
            ("oid", json!(CLIENT)),
            ("tid", json!(OBJECT)),
            ("azp", json!(OBJECT)),
            ("appid", json!(OBJECT)),
            ("scp", json!("access_as_user")),
            ("roles", json!(["Portfolio.Plan", "Portfolio.Execute"])),
        ] {
            let mut other = claims.clone();
            other[key] = wrong;
            assert!(validate(make(other), 1).is_err(), "{key}");
        }
    }
}
