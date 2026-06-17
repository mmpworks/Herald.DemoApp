// pipeline-icons.jsx — small inline SVG icon set, lightweight stand-in for MDI.
// All paths sized for a 16x16 viewBox; `currentColor` so the icon picks up the
// container's text color.

const PipelineIcons = {
  // Brand / nav
  flow:    <path d="M2 4h4l3 4-3 4H2" fill="none" stroke="currentColor" strokeWidth="1.4" strokeLinejoin="round"/>,
  pipe:    <path d="M2 8h12M5 4l-3 4 3 4M11 4l3 4-3 4" fill="none" stroke="currentColor" strokeWidth="1.4" strokeLinejoin="round" strokeLinecap="round"/>,

  // Companions (kernel fast path)
  redact:  <g fill="none" stroke="currentColor" strokeWidth="1.4" strokeLinejoin="round" strokeLinecap="round"><path d="M8 1.5 2 4v4c0 3 2.5 5.5 6 6.5 3.5-1 6-3.5 6-6.5V4z"/><path d="M5.5 8.5 7 10l3.5-3.5"/></g>,
  sample:  <g fill="none" stroke="currentColor" strokeWidth="1.4" strokeLinecap="round"><path d="M4 12 12 4"/><circle cx="5" cy="5" r="1.3"/><circle cx="11" cy="11" r="1.3"/></g>,
  enrich:  <g fill="none" stroke="currentColor" strokeWidth="1.4" strokeLinejoin="round"><path d="M2 6V2h4l8 8-4 4z"/><circle cx="4.5" cy="4.5" r="0.8" fill="currentColor"/></g>,
  dynlvl:  <g fill="none" stroke="currentColor" strokeWidth="1.4" strokeLinecap="round"><path d="M3 4h4M3 8h7M3 12h10"/><circle cx="11" cy="4" r="1.4" fill="currentColor"/></g>,

  // Chain steps
  filter:  <path d="M2 3h12l-4.5 6v4l-3 1.5V9z" fill="none" stroke="currentColor" strokeWidth="1.4" strokeLinejoin="round"/>,
  async:   <g fill="none" stroke="currentColor" strokeWidth="1.4" strokeLinejoin="round" strokeLinecap="round"><path d="m4 2 4 4-4 4"/><path d="M12 14 8 10l4-4"/></g>,
  batch:   <g fill="none" stroke="currentColor" strokeWidth="1.4" strokeLinejoin="round"><path d="M2 4h12v4H2zM2 9h12v4H2z"/></g>,
  render:  <g fill="none" stroke="currentColor" strokeWidth="1.4" strokeLinecap="round"><path d="M2 4h12M2 8h8M2 12h10"/></g>,
  fanout:  <g fill="none" stroke="currentColor" strokeWidth="1.4" strokeLinejoin="round" strokeLinecap="round"><path d="M3 8h4l5-4M7 8l5 4"/><circle cx="2.5" cy="8" r="1" fill="currentColor"/><circle cx="12.5" cy="4" r="1" fill="currentColor"/><circle cx="12.5" cy="12" r="1" fill="currentColor"/></g>,
  swap:    <g fill="none" stroke="currentColor" strokeWidth="1.4" strokeLinejoin="round" strokeLinecap="round"><path d="M2 5h10l-2-2M14 11H4l2 2"/></g>,
  flight:  <g fill="none" stroke="currentColor" strokeWidth="1.4"><circle cx="8" cy="8" r="6"/><path d="M8 5v3l2 2" strokeLinecap="round"/></g>,
  postfilt:<g fill="none" stroke="currentColor" strokeWidth="1.4" strokeLinejoin="round"><path d="M2 3h12l-4.5 6v4l-3 1.5V9z"/><circle cx="12" cy="12" r="2.4" fill="currentColor" opacity=".3"/></g>,

  // Sinks
  file:    <g fill="none" stroke="currentColor" strokeWidth="1.4" strokeLinejoin="round"><path d="M3 1.5h6l4 4V14a.5.5 0 0 1-.5.5h-9a.5.5 0 0 1-.5-.5z"/><path d="M9 1.5V5h4"/></g>,
  console: <g fill="none" stroke="currentColor" strokeWidth="1.4" strokeLinejoin="round" strokeLinecap="round"><rect x="1.5" y="3" width="13" height="10" rx="1"/><path d="m5 7 2 1.5L5 10M9 11h3"/></g>,
  http:    <g fill="none" stroke="currentColor" strokeWidth="1.4"><circle cx="8" cy="8" r="6"/><path d="M2 8h12M8 2c2 2 2.5 4 2.5 6S10 12 8 14c-2-2-2.5-4-2.5-6S6 4 8 2z"/></g>,
  loki:    <g fill="none" stroke="currentColor" strokeWidth="1.4"><ellipse cx="8" cy="3.5" rx="5.5" ry="2"/><path d="M2.5 3.5v9c0 1.1 2.5 2 5.5 2s5.5-.9 5.5-2v-9M2.5 8c0 1.1 2.5 2 5.5 2s5.5-.9 5.5-2"/></g>,
  audit:   <g fill="none" stroke="currentColor" strokeWidth="1.4" strokeLinejoin="round" strokeLinecap="round"><path d="M8 1.5 2 4v4c0 3 2.5 5.5 6 6.5 3.5-1 6-3.5 6-6.5V4z"/><path d="m5.5 8.2 1.8 1.8 3.2-3.6"/></g>,
  kafka:   <g fill="none" stroke="currentColor" strokeWidth="1.4"><circle cx="3.5" cy="8" r="1.6"/><circle cx="12" cy="3" r="1.6"/><circle cx="12" cy="13" r="1.6"/><path d="M5 7.2 10.5 4M5 8.8 10.5 12"/></g>,
  splunk:  <g fill="none" stroke="currentColor" strokeWidth="1.4" strokeLinecap="round"><path d="M2 4c4 1 6 2 10 2-4 0-6 1-10 2M2 10c4 1 6 2 10 2"/></g>,
  elastic: <g fill="none" stroke="currentColor" strokeWidth="1.4"><circle cx="8" cy="8" r="5"/><circle cx="8" cy="8" r="2" fill="currentColor"/></g>,

  // Generic UI
  plus:    <path d="M8 3v10M3 8h10" stroke="currentColor" strokeWidth="1.6" strokeLinecap="round"/>,
  trash:   <g fill="none" stroke="currentColor" strokeWidth="1.4" strokeLinejoin="round" strokeLinecap="round"><path d="M3 4h10M6 4V2.5h4V4M5 4l.5 9h5L11 4M6.5 6v5M9.5 6v5"/></g>,
  edit:    <g fill="none" stroke="currentColor" strokeWidth="1.4" strokeLinejoin="round"><path d="m2 14 .5-3L11 2.5l2.5 2.5L5 13.5z"/></g>,
  play:    <path d="M4 2v12l10-6z" fill="currentColor"/>,
  pause:   <g fill="currentColor"><rect x="3" y="2" width="3" height="12"/><rect x="10" y="2" width="3" height="12"/></g>,
  eye:     <g fill="none" stroke="currentColor" strokeWidth="1.4"><path d="M1 8s2.5-5 7-5 7 5 7 5-2.5 5-7 5-7-5-7-5z"/><circle cx="8" cy="8" r="2"/></g>,
  caret:   <path d="m3 5 5 5 5-5" fill="none" stroke="currentColor" strokeWidth="1.6" strokeLinecap="round" strokeLinejoin="round"/>,
  caretr:  <path d="m6 3 5 5-5 5" fill="none" stroke="currentColor" strokeWidth="1.6" strokeLinecap="round" strokeLinejoin="round"/>,
  warn:    <g fill="none" stroke="currentColor" strokeWidth="1.4" strokeLinejoin="round"><path d="M8 2 1.5 13.5h13z"/><path d="M8 6v3.5M8 11v.5" strokeLinecap="round"/></g>,
  info:    <g fill="none" stroke="currentColor" strokeWidth="1.4"><circle cx="8" cy="8" r="6"/><path d="M8 7v4M8 5v.5" strokeLinecap="round"/></g>,
  search:  <g fill="none" stroke="currentColor" strokeWidth="1.4" strokeLinecap="round"><circle cx="7" cy="7" r="4.5"/><path d="m10.5 10.5 3 3"/></g>,
  cross:   <path d="M3 3l10 10M13 3 3 13" stroke="currentColor" strokeWidth="1.6" strokeLinecap="round"/>,
  grip:    <g fill="currentColor"><circle cx="3" cy="3" r="1"/><circle cx="3" cy="7" r="1"/><circle cx="3" cy="11" r="1"/><circle cx="7" cy="3" r="1"/><circle cx="7" cy="7" r="1"/><circle cx="7" cy="11" r="1"/></g>,
  copy:    <g fill="none" stroke="currentColor" strokeWidth="1.4" strokeLinejoin="round"><rect x="4" y="4" width="9" height="10" rx="1"/><path d="M4 4V3a1 1 0 0 1 1-1h6a1 1 0 0 1 1 1v8"/></g>,
  lock:    <g fill="none" stroke="currentColor" strokeWidth="1.4" strokeLinejoin="round"><rect x="3" y="7" width="10" height="7" rx="1"/><path d="M5 7V4.5a3 3 0 0 1 6 0V7"/></g>,
  sun:     <g fill="none" stroke="currentColor" strokeWidth="1.4" strokeLinecap="round"><circle cx="8" cy="8" r="3"/><path d="M8 1.5v1.5M8 13v1.5M14.5 8H13M3 8H1.5M12.7 3.3l-1 1M4.3 11.7l-1 1M12.7 12.7l-1-1M4.3 4.3l-1-1"/></g>,
  bolt:    <path d="M9 1 3 9h4l-1 6 7-9H9z" fill="currentColor"/>,
};

function Icon({ name, size = 14, style }) {
  return (
    <svg width={size} height={size} viewBox="0 0 16 16" style={style}>
      {PipelineIcons[name] || null}
    </svg>
  );
}

window.PipelineIcons = PipelineIcons;
window.Icon = Icon;
