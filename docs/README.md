# Design Notes

Read [ARCHITECTURE.md](../ARCHITECTURE.md) first. It owns cross-cutting terms and
invariants. These notes describe current subsystem mechanics and tunable limits;
they do not redefine the architecture. Explicitly deferred work is tracked in
[README.md](../README.md#current-status).

Choose a note by the mechanism you need to understand or change:

| question | note |
|---|---|
| How are identity, startup paths, owner config, providers, tools, and limits resolved? | [Layout And Config](layout-and-config.md) |
| How do exact recall, curated memory, frame furnishing, overflow, and rebuild work? | [Memory Design](memory.md) |
| What is unconfined today, and what must a future managed-sandbox proposal resolve? | [Sandbox Boundary](sandbox.md) |

For repository-wide security claims, use [SECURITY.md](../SECURITY.md). For
project-owned external MCP adapters, use [mcp/README.md](../mcp/README.md).
