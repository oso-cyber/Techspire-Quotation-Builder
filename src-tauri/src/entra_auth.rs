use std::time::{Duration, Instant};

use reqwest::Client;
use serde::Deserialize;
use tauri::State;
use tokio::sync::Mutex;

#[derive(Default)]
pub struct EntraAuthState {
    session: Mutex<Option<TokenSession>>,
}

struct TokenSession {
    access_token: String,
    refresh_token: Option<String>,
    expires_at: Instant,
    tenant_id: String,
    client_id: String,
    scope: String,
    app_session_id: Option<String>,
}

#[derive(Deserialize)]
struct TokenResponse {
    access_token: String,
    expires_in: u64,
    refresh_token: Option<String>,
}

#[tauri::command]
pub async fn exchange_auth_code(
    code: String,
    code_verifier: String,
    redirect_uri: String,
    tenant_id: String,
    client_id: String,
    api_client_id: String,
    scope: String,
    state: State<'_, EntraAuthState>,
) -> Result<(), String> {
    validate_guid(&tenant_id)?;
    validate_guid(&client_id)?;
    validate_guid(&api_client_id)?;
    validate_code_verifier(&code_verifier)?;
    validate_redirect_uri(&redirect_uri)?;
    validate_oauth_scope(&scope, &api_client_id)?;
    if code.is_empty() {
        return Err("The Entra sign-in request has invalid parameters.".into());
    }

    let response = Client::new()
        .post(token_endpoint(&tenant_id))
        .form(&[
            ("client_id", client_id.as_str()),
            ("grant_type", "authorization_code"),
            ("code", code.as_str()),
            ("redirect_uri", redirect_uri.as_str()),
            ("code_verifier", code_verifier.as_str()),
            ("scope", scope.as_str()),
        ])
        .send()
        .await
        .map_err(|_| "Could not reach the Entra token service.".to_string())?;
    let status = response.status();
    if !status.is_success() {
        return Err(format!("Entra token exchange failed (HTTP {status})."));
    }

    let token = response
        .json::<TokenResponse>()
        .await
        .map_err(|_| "Entra returned an invalid token response.".to_string())?;
    if token.access_token.is_empty() || token.expires_in == 0 {
        return Err("Entra returned an expired or incomplete access token.".into());
    }

    *state.session.lock().await = Some(TokenSession {
        access_token: token.access_token,
        refresh_token: token.refresh_token,
        expires_at: Instant::now() + Duration::from_secs(token.expires_in),
        tenant_id,
        client_id,
        scope,
        app_session_id: None,
    });

    Ok(())
}

#[tauri::command]
pub async fn get_access_token(state: State<'_, EntraAuthState>) -> Result<String, String> {
    let mut session = state.session.lock().await;
    let current = session
        .as_mut()
        .ok_or_else(|| "Sign in to continue.".to_string())?;
    if current.expires_at > Instant::now() + Duration::from_secs(60) {
        return Ok(current.access_token.clone());
    }

    let refresh_token = current
        .refresh_token
        .as_deref()
        .ok_or_else(|| "Your sign-in expired. Sign in again.".to_string())?;
    let response = Client::new()
        .post(token_endpoint(&current.tenant_id))
        .form(&[
            ("client_id", current.client_id.as_str()),
            ("grant_type", "refresh_token"),
            ("refresh_token", refresh_token),
            ("scope", current.scope.as_str()),
        ])
        .send()
        .await
        .map_err(|_| "Could not refresh the Entra sign-in.".to_string())?;
    let status = response.status();
    if !status.is_success() {
        session.take();
        return Err(format!(
            "Entra token refresh failed (HTTP {status}). Sign in again."
        ));
    }

    let token = match response.json::<TokenResponse>().await {
        Ok(token) if !token.access_token.is_empty() && token.expires_in > 0 => token,
        _ => {
            session.take();
            return Err("Entra returned an invalid refresh response. Sign in again.".into());
        }
    };

    let current = session
        .as_mut()
        .ok_or_else(|| "Sign in to continue.".to_string())?;
    current.access_token = token.access_token;
    current.refresh_token = token
        .refresh_token
        .or_else(|| current.refresh_token.clone());
    current.expires_at = Instant::now() + Duration::from_secs(token.expires_in);
    Ok(current.access_token.clone())
}

#[tauri::command]
pub async fn get_app_session_id(
    state: State<'_, EntraAuthState>,
) -> Result<Option<String>, String> {
    Ok(state
        .session
        .lock()
        .await
        .as_ref()
        .and_then(|session| session.app_session_id.clone()))
}

#[tauri::command]
pub async fn set_app_session_id(
    session_id: String,
    state: State<'_, EntraAuthState>,
) -> Result<(), String> {
    if session_id.len() != 64 || !session_id.bytes().all(|byte| byte.is_ascii_hexdigit()) {
        return Err("The API returned an invalid session identifier.".into());
    }

    let mut session = state.session.lock().await;
    let current = session
        .as_mut()
        .ok_or_else(|| "Sign in to continue.".to_string())?;
    current.app_session_id = Some(session_id);
    Ok(())
}

#[tauri::command]
pub async fn clear_auth(state: State<'_, EntraAuthState>) -> Result<(), String> {
    state.session.lock().await.take();
    Ok(())
}

fn token_endpoint(tenant_id: &str) -> String {
    format!("https://login.microsoftonline.com/{tenant_id}/oauth2/v2.0/token")
}

fn validate_oauth_scope(scope: &str, api_client_id: &str) -> Result<(), String> {
    let api_scope = format!("api://{api_client_id}/access_as_user");
    let scopes: Vec<_> = scope.split_whitespace().collect();
    if scopes.contains(&"openid")
        && scopes.contains(&"profile")
        && scopes.contains(&"offline_access")
        && scopes.contains(&api_scope.as_str())
        && scopes.len() == 4
    {
        Ok(())
    } else {
        Err("The Entra sign-in request has invalid parameters.".into())
    }
}

fn validate_guid(value: &str) -> Result<(), String> {
    let valid = value.len() == 36
        && value.bytes().enumerate().all(|(index, byte)| {
            if matches!(index, 8 | 13 | 18 | 23) {
                byte == b'-'
            } else {
                byte.is_ascii_hexdigit()
            }
        });
    if valid {
        Ok(())
    } else {
        Err("The Entra tenant or client ID is invalid.".into())
    }
}

fn validate_code_verifier(value: &str) -> Result<(), String> {
    if (43..=128).contains(&value.len())
        && value
            .bytes()
            .all(|byte| byte.is_ascii_alphanumeric() || b"-._~".contains(&byte))
    {
        Ok(())
    } else {
        Err("The PKCE verifier is invalid.".into())
    }
}

fn validate_redirect_uri(value: &str) -> Result<(), String> {
    let uri =
        reqwest::Url::parse(value).map_err(|_| "The Entra redirect URI is invalid.".to_string())?;
    if uri.scheme() == "http"
        && uri.host_str() == Some("localhost")
        && uri.port().is_some()
        && uri.path() == "/"
        && uri.query().is_none()
        && uri.fragment().is_none()
    {
        Ok(())
    } else {
        Err("The Entra redirect URI must use the registered localhost callback.".into())
    }
}

#[cfg(test)]
mod tests {
    use super::validate_oauth_scope;

    #[test]
    fn validates_scope_against_api_client_id_not_desktop_client_id() {
        let scope = "openid profile offline_access api://c586f11c-f9e4-49b0-8c95-a8c238d79304/access_as_user";

        assert!(validate_oauth_scope(
            scope,
            "c586f11c-f9e4-49b0-8c95-a8c238d79304"
        )
        .is_ok());
        assert!(validate_oauth_scope(
            scope,
            "4a1a2cf2-34bf-4b9f-984b-d3a58e91b308"
        )
        .is_err());
    }
}
