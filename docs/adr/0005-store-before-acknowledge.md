# 5. Store before acknowledging

Date: 2027-01-01. Status: accepted.

## Context

An MLLP sender deletes a message from its own queue when it gets AA. If the engine acknowledges first and then crashes, the message is lost with no trace on either side.

## Decision

The source writes the raw message to the store before anything else. With `response: onReceive` the sender gets AA right after that write; with `afterProcessing` it gets the result once all destinations have been attempted. Messages left in the received state are processed again at the next start.

## Consequences

- No acknowledged message is lost on a crash or power cut (SQLite commits are durable in WAL mode).
- A crash between processing and recording the result can cause a message to be processed twice after restart. Receivers must tolerate duplicates by control id, which HL7 receivers generally do.
