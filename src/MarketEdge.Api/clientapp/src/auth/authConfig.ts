import type { Configuration } from '@azure/msal-browser';

/** Shape returned by the API's GET /api/auth/config endpoint. */
export interface ApiAuthConfig {
  enabled: boolean;
  clientId: string | null;
  authority: string | null;
  /** Fully-qualified API scopes, e.g. ["api://<api-client-id>/access_as_user"]. */
  scopes: string[];
}

export async function fetchAuthConfig(): Promise<ApiAuthConfig> {
  const res = await fetch('/api/auth/config', { cache: 'no-store' });
  if (!res.ok) throw new Error('Sign-in configuration unavailable.');
  const cfg: ApiAuthConfig = await res.json();
  if (cfg.enabled !== false && (cfg.enabled !== true || !cfg.clientId || !cfg.authority || !cfg.scopes?.length)) {
    throw new Error('Invalid sign-in configuration.');
  }
  return cfg;
}

/** Builds an MSAL configuration from the API-provided auth config. */
export function buildMsalConfig(cfg: ApiAuthConfig): Configuration {
  return {
    auth: {
      clientId: cfg.clientId!,
      authority: cfg.authority!,
      redirectUri: window.location.origin,
      postLogoutRedirectUri: window.location.origin,
    },
    cache: {
      cacheLocation: 'localStorage',
    },
  };
}
