use super::*;
use reqwest::header::HeaderValue;
use uuid::uuid;

#[cfg(test)]
mod tests;

const TENANT: Uuid = uuid!("d526fa6e-1799-4b62-b774-984a64102a2d");
const API_APP: Uuid = uuid!("46dd4800-5daf-4625-a493-94607daeba42");
const API_ORIGIN: &str = "https://market-edge-dr-api-01.azurewebsites.net/";
const EXCHANGE_AUDIENCE: &str = "api://AzureADTokenExchange";
const ASSERTION_TYPE: &str = "urn:ietf:params:oauth:client-assertion-type:jwt-bearer";
pub(super) const STATUS_ONLY: ApiError =
    ApiError::Configuration("aca-federated requires direct paper-schedule-worker <lane> --status");

#[derive(Clone, Copy)]
struct App {
    client: Uuid,
    principal: Uuid,
}

const PLANNER: App = App {
    client: uuid!("31a501e5-2ddd-4fba-ad6c-6ca63d5587cc"),
    principal: uuid!("a0ea0c0f-4aa3-4644-8876-a09bd2fd8be2"),
};
const EXECUTOR: App = App {
    client: uuid!("dae427e9-0df0-4733-ae6e-54e9bd5a1d16"),
    principal: uuid!("432a1a10-971b-45eb-80a4-f7988894bc85"),
};

pub(crate) fn guard_federated_command(args: &[String]) -> Result<(), ApiError> {
    for (mode, lane) in [
        ("MARKETEDGE_PAPER_PLAN_AUTH", Some("planner")),
        ("MARKETEDGE_PAPER_EXEC_AUTH", Some("executor")),
        ("MARKETEDGE_PAPER_POSITIONS_AUTH", None),
    ] {
        if env::var(mode).as_deref() == Ok("aca-federated") {
            check_command(args, lane)?;
        }
    }
    Ok(())
}

fn check_command(args: &[String], lane: Option<&str>) -> Result<(), ApiError> {
    match args {
        [cmd, selected, status]
            if cmd == "paper-schedule-worker"
                && Some(selected.as_str()) == lane
                && status == "--status" =>
        {
            Ok(())
        }
        _ => Err(STATUS_ONLY),
    }
}

pub(super) fn identity_endpoint(value: &str) -> Result<Url, ApiError> {
    let invalid =
        || ApiError::Configuration("IDENTITY_ENDPOINT (expected numeric local ACA token endpoint)");
    let url = Url::parse(value).map_err(|_| invalid())?;
    // Require canonical spelling too: no URL parser normalization of userinfo,
    // alternative IP representations, backslashes, or dot segments.
    if url.as_str() != value
        || url.scheme() != "http"
        || !url.username().is_empty()
        || url.password().is_some()
        || url.path() != "/msi/token"
        || url.query().is_some()
        || url.fragment().is_some()
        || !matches!(
            (url.host_str(), url.port()),
            (Some("127.0.0.1" | "[::1]"), Some(1..)) | (Some("169.254.255.2"), Some(8081))
        )
    {
        return Err(invalid());
    }
    Ok(url)
}

pub(super) struct Federation {
    app: App,
    mi_client: Uuid,
    mi_principal: Uuid,
    identity_endpoint: Url,
    identity_header: HeaderValue,
}

#[derive(Deserialize)]
struct AssertionResponse {
    access_token: String,
    token_type: String,
    expires_on: Lifetime,
    resource: Option<String>,
    client_id: Option<Uuid>,
}

#[derive(Deserialize)]
struct AssertionClaims {
    iss: String,
    aud: String,
    tid: Uuid,
    oid: Uuid,
    sub: String,
    appid: Option<Uuid>,
    azp: Option<Uuid>,
}

impl Federation {
    pub(super) fn from_env(
        access: Access,
        base: &Url,
        resource: &str,
        client_key: &'static str,
        secret_key: &'static str,
    ) -> Result<Self, ApiError> {
        let tenant = configured_uuid("MARKETEDGE_PAPER_TENANT_ID")?;
        Self::check_target(base, resource, tenant, env::var_os(secret_key).is_some())?;
        let mi_client = configured_uuid("MARKETEDGE_PAPER_FEDERATED_MI_CLIENT_ID")?;
        let mi_principal = configured_uuid("MARKETEDGE_PAPER_FEDERATED_MI_PRINCIPAL_ID")?;
        let app = Self::bound_app(
            access,
            configured_uuid(client_key)?,
            mi_client,
            mi_principal,
        )?;
        let identity_endpoint = identity_endpoint(&configured("IDENTITY_ENDPOINT")?)?;
        let mut identity_header = HeaderValue::from_str(&configured("IDENTITY_HEADER")?)
            .map_err(|_| ApiError::Configuration("IDENTITY_HEADER"))?;
        identity_header.set_sensitive(true);
        Ok(Self {
            app,
            mi_client,
            mi_principal,
            identity_endpoint,
            identity_header,
        })
    }

    fn check_target(
        base: &Url,
        resource: &str,
        tenant: Uuid,
        has_secret: bool,
    ) -> Result<(), ApiError> {
        if base.as_str() != API_ORIGIN || resource != format!("api://{API_APP}") || tenant != TENANT
        {
            return Err(ApiError::Configuration(
                "aca-federated production API origin, audience and tenant required",
            ));
        }
        if has_secret {
            return Err(ApiError::Configuration(
                "aca-federated forbids a client secret",
            ));
        }
        Ok(())
    }

    fn bound_app(
        access: Access,
        client: Uuid,
        mi_client: Uuid,
        mi_principal: Uuid,
    ) -> Result<App, ApiError> {
        let app = match access {
            Access::Plan => PLANNER,
            Access::Execute => EXECUTOR,
            _ => return Err(STATUS_ONLY),
        };
        let reserved = [
            Uuid::nil(),
            PLANNER.client,
            PLANNER.principal,
            EXECUTOR.client,
            EXECUTOR.principal,
            API_APP,
            TENANT,
        ];
        if client != app.client
            || mi_client == mi_principal
            || reserved.contains(&mi_client)
            || reserved.contains(&mi_principal)
        {
            return Err(ApiError::Configuration(
                "aca-federated requires the lane app and a distinct dedicated managed identity",
            ));
        }
        Ok(app)
    }

    pub(super) fn app_client(&self) -> Uuid {
        self.app.client
    }

    // Local checks can reject the wrong identity, not authenticate it: Entra
    // validates the signed assertion and MarketEdge validates the API bearer.
    fn check_assertion(&self, response: &AssertionResponse) -> Result<(), ApiError> {
        let invalid = || ApiError::Body("ACA identity assertion");
        let claims: AssertionClaims = jwt_claims(&response.access_token).ok_or_else(invalid)?;
        if !valid_bearer(&response.token_type, &response.access_token)
            || response
                .resource
                .as_deref()
                .is_some_and(|r| r != EXCHANGE_AUDIENCE)
            || response.client_id.is_some_and(|id| id != self.mi_client)
            || claims.iss != format!("https://login.microsoftonline.com/{TENANT}/v2.0")
            || claims.aud != EXCHANGE_AUDIENCE
            || claims.tid != TENANT
            || claims.oid != self.mi_principal
            || claims.sub != self.mi_principal.to_string()
            || claims.azp.is_some_and(|id| id != self.mi_client)
            || claims.appid.is_some_and(|id| id != self.mi_client)
        {
            return Err(invalid());
        }
        Ok(())
    }

    pub(super) async fn exchange_request(
        &self,
        http: &Client,
    ) -> Result<reqwest::RequestBuilder, ApiError> {
        const ACTION: &str = "ACA identity assertion";
        let response = http
            .get(self.identity_endpoint.clone())
            .header("X-IDENTITY-HEADER", self.identity_header.clone())
            .query(&[
                ("api-version", "2019-08-01"),
                ("resource", EXCHANGE_AUDIENCE),
                ("client_id", &self.mi_client.to_string()),
            ])
            .send()
            .await
            .map_err(|_| ApiError::Transport(ACTION))?;
        let assertion: AssertionResponse = json_body(response, ACTION, TOKEN_BYTES).await?;
        self.check_assertion(&assertion)?;
        if !assertion
            .expires_on
            .seconds()
            .is_some_and(|n| n > chrono::Utc::now().timestamp() as u64)
        {
            return Err(ApiError::Body(ACTION));
        }
        Ok(http.post(entra_token_endpoint(TENANT)).form(&[
            ("grant_type", "client_credentials"),
            ("client_id", &self.app.client.to_string()),
            ("scope", &format!("api://{API_APP}/.default")),
            ("client_assertion_type", ASSERTION_TYPE),
            ("client_assertion", &assertion.access_token),
        ]))
    }

    pub(super) fn check_api_identity(
        &self,
        tenant: Option<Uuid>,
        principal: Option<Uuid>,
        audience: Option<&str>,
    ) -> Result<(), ApiError> {
        if tenant != Some(TENANT)
            || principal != Some(self.app.principal)
            || !audience
                .is_some_and(|aud| aud == API_APP.to_string() || aud == format!("api://{API_APP}"))
        {
            return Err(ApiError::Body("federated MarketEdge token"));
        }
        Ok(())
    }
}
