# 4. One strict FIFO queue per destination

Date: 2027-01-01. Status: accepted.

## Context

When a receiving system is down, messages must wait and be delivered later. Receivers such as an EMR apply ADT events in order: a transfer that arrives before the admission it refers to is rejected or, worse, applied to the wrong state.

## Decision

Each destination has its own queue worker. Once anything is queued for a destination, every new message for it joins the queue, even if a direct send might now succeed. The worker retries only the head of the queue.

Failures are classified. AR and CR acknowledgements, HTTP 4xx (other than 408 and 429) and encoding errors are permanent: the head is marked as errored and the queue moves on. AE, CE, timeouts and connection errors are transient and retried.

## Consequences

- Order is preserved per destination, and one slow destination does not delay the others.
- A receiver that keeps answering AE for one message blocks its queue. That is visible on the console (queue depth, last error, a dashed amber cable), and operators can set `maxRetries` or clear the queue. Silently skipping would be worse.
