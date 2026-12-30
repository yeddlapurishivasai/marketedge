import { useEffect, useState, type FormEvent } from 'react';
import { Link } from 'react-router-dom';
import { authFetch } from '../api';
import './PortfolioCatalog.css';

type Role = 'Admin' | 'User';
type Member = { objectId: string; displayName: string; role: Role; enabled: boolean; version: number };
type AccessList = { rootAdminObjectId: string; users: Member[] };

async function request(path: string, init?: RequestInit) {
  const response = await authFetch(`/api/admin/users${path}`, { cache: 'no-store', ...init });
  if (!response.ok) {
    const problem = response.headers.get('content-type')?.includes('json') ? await response.json() : null;
    throw new Error(problem?.title ?? `Cannot manage users (${response.status}).`);
  }
  return response;
}

export default function UsersPage() {
  const [access, setAccess] = useState<AccessList>();
  const [error, setError] = useState('');
  const [busy, setBusy] = useState(true);
  const [revision, setRevision] = useState(0);
  useEffect(() => {
    const controller = new AbortController();
    void request('', { signal: controller.signal }).then(response => response.json()).then(value => {
      if (!controller.signal.aborted) setAccess(value);
    }).catch(e => {
      if (!controller.signal.aborted) setError(e instanceof Error ? e.message : 'Cannot load users.');
    }).finally(() => {
      if (!controller.signal.aborted) setBusy(false);
    });
    return () => controller.abort();
  }, [revision]);

  function refresh() {
    setBusy(true);
    setError('');
    setRevision(value => value + 1);
  }

  async function save({ objectId, displayName, role, enabled, version }: Member, form?: HTMLFormElement) {
    if (!window.confirm(`${enabled ? `Grant ${role} access to` : 'Disable access for'} ${displayName}?\nObject ID: ${objectId}`)) return;
    setBusy(true);
    setError('');
    try {
      await request(`/${objectId}`, { method: 'PUT', headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ role, enabled, version, displayName: version === 0 ? displayName : undefined }) });
      form?.reset();
      refresh();
    } catch (e) {
      setError(e instanceof Error ? e.message : 'Access update failed.');
      setBusy(false);
    }
  }

  function add(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const fields = new FormData(event.currentTarget);
    const objectId = String(fields.get('objectId') ?? '').trim().toLowerCase();
    const displayName = String(fields.get('displayName') ?? '').trim();
    const role = fields.get('role') === 'Admin' ? 'Admin' : 'User';
    if (!/^[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}$/.test(objectId) || objectId === '00000000-0000-0000-0000-000000000000') {
      setError('Enter a valid Microsoft Entra user object ID.');
      return;
    }
    if (!displayName) {
      setError('Enter a display name.');
      return;
    }
    void save({ objectId, displayName, role, enabled: true, version: 0 }, event.currentTarget);
  }

  return <main className="page portfolio-catalog">
    <Link to="/admin" className="back-link">Admin</Link>
    <h1 className="page-title">MarketEdge users</h1>
    <p>Copy the user's Object ID from Microsoft Entra in this tenant. For guests, use the guest account's ID in this tenant.
      The name is a label only. Check the ID before granting access.</p>
    <form onSubmit={add} autoComplete="off">
      <fieldset disabled={busy || !access}>
        <label>Entra object ID (OID)
          <input className="form-input" name="objectId" required placeholder="xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx" spellCheck={false} />
        </label>
        <div className="catalog-grid">
          <label>Display name<input className="form-input" name="displayName" maxLength={256} required /></label>
          <label>Role<select className="form-input" name="role" defaultValue="User">
            <option>User</option><option>Admin</option>
          </select></label>
          <button type="submit" className="btn btn-primary">Add User</button>
        </div>
      </fieldset>
    </form>
    {error && <p className="error-box" role="alert">{error}</p>}
    <div className="catalog-row"><h2>Access</h2>
      <button className="btn btn-outline" disabled={busy} onClick={refresh}>Refresh</button></div>
    {access && <p>Root Admin · managed by deployment · {access.rootAdminObjectId}</p>}
    {access?.users.map(u => <div className="catalog-row catalog-entry" key={u.objectId}>
      <div><strong>{u.displayName}</strong> · {u.enabled ? 'Active' : 'Disabled'}<p>{u.objectId}</p></div>
      <div className="catalog-actions">
        <select aria-label={`Role for ${u.displayName}`} className="form-input" value={u.role} disabled={busy || !u.enabled}
          onChange={e => void save({ ...u, role: e.target.value === 'Admin' ? 'Admin' : 'User' })}>
          <option>User</option><option>Admin</option>
        </select>
        <button className="btn btn-outline" disabled={busy}
          onClick={() => void save({ ...u, enabled: !u.enabled })}>{u.enabled ? 'Disable' : 'Restore'}</button>
      </div>
    </div>)}
  </main>;
}
