import { Bot, ExternalLink, Link2, MessagesSquare } from 'lucide-react';
import type { AuthState } from '../auth/AuthProvider';

export default function OpenClawPage({ links }: { links: NonNullable<AuthState['openClaw']> }) {
  return <main className="home-hero openclaw-page">
    <div className="home-logo"><Bot size={32} /></div>
    <h1 className="home-title">OpenClaw</h1>
    <p className="home-desc">Research Indian and US stocks with TheWrap. Both links open in a new tab.</p>
    <div className="menu-grid">
      <a className="menu-card" href={links.connect} target="_blank" rel="noopener noreferrer">
        <span className="menu-card-icon stocks"><Link2 size={22} /></span>
        <div className="menu-card-text">
          <h2>Connect TheWrap <ExternalLink size={15} /></h2>
          <p>Expand <strong>thewrap</strong> in MCP settings, select Sign in and use Google to allow read access.</p>
        </div>
      </a>
      <a className="menu-card" href={links.chat} target="_blank" rel="noopener noreferrer">
        <span className="menu-card-icon analysis"><MessagesSquare size={22} /></span>
        <div className="menu-card-text">
          <h2>Open Chat <ExternalLink size={15} /></h2>
          <p>Already connected? Ask a question. New chats use Sol by default. Choose Astra in the model picker.</p>
        </div>
      </a>
    </div>
    <div className="openclaw-notes">
      <p>Use your Microsoft account for OpenClaw. TheWrap requires a paid membership and a free app slot.
        Access includes your notes and watchlists. Prompts and tool results go to Foundry.</p>
      <p>Chat history and sign-in are temporary. If the server is replaced or access expires, connect TheWrap again.</p>
    </div>
  </main>;
}
