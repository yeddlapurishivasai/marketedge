import { createContext, useContext, useEffect, useMemo, useState, type ReactNode } from 'react';
import {
  PublicClientApplication,
  InteractionType,
  InteractionRequiredAuthError,
  EventType,
  type AccountInfo,
} from '@azure/msal-browser';
import {
  MsalProvider,
  MsalAuthenticationTemplate,
  useMsal,
  type MsalAuthenticationResult,
} from '@azure/msal-react';
import { fetchAuthConfig, buildMsalConfig } from './authConfig';
import { authFetch, setTokenProvider, setUnauthorizedHandler } from '../api';

export interface AuthState {
  /** True when Azure Entra auth is active; false when disabled via config. */
  enabled: boolean;
  canManage: boolean;
  openClaw?: { connect: string; chat: string };
  accountId?: string;
  name: string | null;
  username: string | null;
  signOut: () => void;
}

const disabledState: AuthState = { enabled: false, canManage: true, name: null, username: null, signOut: () => {} };

const AuthContext = createContext<AuthState>(disabledState);

// eslint-disable-next-line react-refresh/only-export-components
export function useAuth(): AuthState {
  return useContext(AuthContext);
}

type BootState =
  | { status: 'loading' }
  | { status: 'unavailable' }
  | { status: 'disabled' }
  | { status: 'ready'; pca: PublicClientApplication; scopes: string[] };

/**
 * Bootstraps authentication. Fetches config from the API; when auth is disabled
 * it renders children directly. When enabled it initialises MSAL, gates the app
 * behind an interactive login, and registers a token provider so api.ts attaches
 * a bearer token to every request.
 */
export function AuthProvider({ children }: { children: ReactNode }) {
  const [state, setState] = useState<BootState>({ status: 'loading' });

  useEffect(() => {
    let cancelled = false;

    (async () => {
      const cfg = await fetchAuthConfig();

      if (!cfg.enabled) {
        setTokenProvider(null);
        setUnauthorizedHandler(null);
        if (!cancelled) setState({ status: 'disabled' });
        return;
      }

      const pca = new PublicClientApplication(buildMsalConfig(cfg));
      await pca.initialize();
      await pca.handleRedirectPromise();

      const accounts = pca.getAllAccounts();
      if (accounts.length > 0 && !pca.getActiveAccount()) {
        pca.setActiveAccount(accounts[0]);
      }

      pca.addEventCallback((event) => {
        if (event.eventType === EventType.LOGIN_SUCCESS && event.payload && 'account' in event.payload) {
          const account = (event.payload as { account?: AccountInfo }).account;
          if (account) pca.setActiveAccount(account);
        }
      });

      let redirecting = false;
      const redirectToLogin = async (account?: AccountInfo) => {
        if (redirecting) return;
        redirecting = true;
        await pca.loginRedirect({
          scopes: cfg.scopes,
          prompt: 'login',
          loginHint: account?.username,
        });
      };

      setUnauthorizedHandler(async () => {
        const account = pca.getActiveAccount() ?? pca.getAllAccounts()[0];
        await redirectToLogin(account);
      });

      // Every API request runs through this to get a fresh access token.
      const getAccessToken = async () => {
        const account = pca.getActiveAccount() ?? pca.getAllAccounts()[0];
        if (!account) return null;
        try {
          const result = await pca.acquireTokenSilent({ scopes: cfg.scopes, account });
          return result.accessToken;
        } catch (err) {
          if (err instanceof InteractionRequiredAuthError) {
            await redirectToLogin(account);
          }
          return null;
        }
      };
      setTokenProvider(getAccessToken);

      if (!cancelled) setState({ status: 'ready', pca, scopes: cfg.scopes });
    })().catch(() => { if (!cancelled) setState({ status: 'unavailable' }); });

    return () => {
      cancelled = true;
    };
  }, []);

  if (state.status === 'loading') {
    return <div className="auth-loading">Loading…</div>;
  }

  if (state.status === 'unavailable') {
    return <div className="auth-loading" role="alert">Cannot initialize sign-in. Reload to retry.</div>;
  }
  if (state.status === 'disabled') {
    return <AuthContext.Provider value={disabledState}>{children}</AuthContext.Provider>;
  }

  return (
    <MsalProvider instance={state.pca}>
      <MsalAuthenticationTemplate
        interactionType={InteractionType.Redirect}
        authenticationRequest={{ scopes: state.scopes }}
        loadingComponent={AuthLoading}
        errorComponent={AuthErrorView}
      >
        <AuthedShell>{children}</AuthedShell>
      </MsalAuthenticationTemplate>
    </MsalProvider>
  );
}

function AuthedShell({ children }: { children: ReactNode }) {
  const { instance, accounts } = useMsal();
  const account = instance.getActiveAccount() ?? accounts[0] ?? null;
  const key = account && `${account.tenantId}:${account.localAccountId}`;
  const [access, setAccess] = useState<{ key: string; role?: 'Admin' | 'User'; openClaw?: AuthState['openClaw']; error?: string }>();
  useEffect(() => {
    if (!key) return;
    const controller = new AbortController();
    async function check(id: string) {
      try {
        const response = await authFetch('/api/auth/me', { cache: 'no-store', signal: controller.signal });
        if (response.status === 403) {
          setAccess({ key: id, error: 'Access not granted. Contact a MarketEdge Admin.' });
          return;
        }
        if (!response.ok) throw new Error('Access check failed');
        const { applicationRole, openClaw } = await response.json();
        if (applicationRole !== 'Admin' && applicationRole !== 'User') throw new Error('Unknown role');
        if (!controller.signal.aborted) setAccess({
          key: id, role: applicationRole, openClaw: applicationRole === 'Admin' ? openClaw ?? undefined : undefined,
        });
      } catch {
        if (!controller.signal.aborted) setAccess({ key: id, error: 'Cannot verify MarketEdge access. Reload to retry.' });
      }
    }
    const refresh = () => void check(key);
    refresh();
    window.addEventListener('focus', refresh);
    const timer = window.setInterval(refresh, 60000);
    return () => { controller.abort(); window.removeEventListener('focus', refresh); window.clearInterval(timer); };
  }, [key]);

  const value = useMemo<AuthState>(
    () => ({
      enabled: true,
      canManage: access?.role === 'Admin',
      openClaw: access?.openClaw,
      accountId: account ? `${account.tenantId}:${account.localAccountId}` : undefined,
      name: account?.name ?? null,
      username: account?.username ?? null,
      signOut: () => {
        setAccess(undefined);
        void instance.logoutRedirect();
      },
    }),
    [instance, account, access?.role, access?.openClaw],
  );

  if (!key || access?.key !== key) return <AuthLoading />;
  if (access.error) return <main className="auth-loading"><p role="alert">{access.error}</p>
    <button className="btn btn-outline" onClick={value.signOut}>Sign out</button></main>;
  return <AuthContext.Provider key={`${key}:${access.role}`} value={value}>{children}</AuthContext.Provider>;
}

function AuthLoading() {
  return <div className="auth-loading">Signing in…</div>;
}

function AuthErrorView(result: MsalAuthenticationResult) {
  return (
    <div className="auth-loading">
      Authentication error: {result.error?.errorMessage ?? 'Sign-in failed.'}
    </div>
  );
}
