type SettingsLink = { href: string; title: string; description: string };

export function PortfolioSettingsNavigation({ showSwingSections }: { showSwingSections: boolean }) {
  const sections: SettingsLink[] = [
    { href: '#portfolio-basics-settings', title: 'Portfolio details', description: 'Name, model, risk limit, and watchlist preferences' },
    ...(showSwingSections ? [
      { href: '#portfolio-calendar-settings', title: 'Exchange calendar', description: 'Verified trading sessions and coverage' },
      { href: '#portfolio-schedule-settings', title: 'Run schedule', description: 'Unattended paper runs and recent activity' },
    ] : []),
    { href: '#portfolio-telegram-settings', title: 'Telegram', description: 'Topic setup, account linking, and notifications' },
    { href: '#portfolio-archive-settings', title: 'Archive', description: 'Make this portfolio read-only' },
  ];

  return <nav className="portfolio-settings-nav" aria-label="Portfolio settings sections">
    {sections.map(section => <a key={section.href} href={section.href}>
      <span className="portfolio-settings-nav-copy">
        <strong>{section.title}</strong>
        <small>{section.description}</small>
      </span>
      <span className="portfolio-settings-nav-arrow" aria-hidden="true">→</span>
    </a>)}
  </nav>;
}
