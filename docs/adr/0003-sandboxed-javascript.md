# 3. Sandboxed JavaScript for custom logic

Date: 2027-01-01. Status: accepted.

## Context

Declarative steps cover most mappings, but every real interface has one rule that needs code. Interface analysts coming from other engines already write JavaScript. Running C# scripts would give full access to the server, and a bad script could take the engine down.

## Decision

Embed [Jint](https://github.com/sebastienros/jint), a JavaScript interpreter written in .NET. Each run gets a fresh engine with a time limit, a memory limit and a recursion limit, and no CLR interop. The script sees a small API: the message, the maps, lookups, HL7 helpers, a logger and the router.

HL7 is exposed through path methods (`msg.get('PID-5.1')`) rather than an object tree, because paths are what analysts already write in specifications.

## Consequences

- A runaway loop fails one message with a clear error instead of hanging a channel.
- Scripts cannot read files or call services directly. That is deliberate: I/O belongs in connectors, where it is retried and logged.
- Interpretation is slower than compiled code. Parsed scripts are cached, so a typical transformer adds little to a message's processing time; the console shows the time per message.
