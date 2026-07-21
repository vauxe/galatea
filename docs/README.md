# Design Notes

Read [ARCHITECTURE.md](../ARCHITECTURE.md) first. It owns cross-cutting terms and
invariants. These notes describe current subsystem mechanics and tunable limits;
they do not redefine the architecture. Explicitly deferred work is tracked in
[README.md](../README.md#current-status).

| note | scope |
|---|---|
| [Layout And Config](layout-and-config.md) | Role, project, config, provider and tool authority, store layout, and limits. |
| [Memory Design](memory.md) | Exact recall, curated memory, frame furnishing, overflow, and rebuild behavior. |
| [Sandbox Boundary](sandbox.md) | Current unconfined execution and requirements for a future managed sandbox. |
