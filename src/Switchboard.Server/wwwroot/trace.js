import { h } from './dom.js';

// The trace id of a message, linked to the trace backend when Switchboard:Telemetry:TraceUrlTemplate is set.
// Only http(s) templates become links: the template comes from configuration, but a link is still a link.
export function traceLink(traceId, template) {
  if (!template || !/^https?:\/\//i.test(template)) return traceId;
  const href = template.replaceAll('{traceId}', encodeURIComponent(traceId));
  return h('a', { href, target: '_blank', rel: 'noopener noreferrer', title: 'Open the trace in a new tab' }, traceId);
}
