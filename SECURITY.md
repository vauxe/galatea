# Security

Galatea is **self-hosted**: you clone the code and run an instance on hardware you keep. There is no
service, no shared instance, and no telemetry. The notes below describe the security model and how
to report a vulnerability.

## The model (read before granting tools)

- **Secrets.** Provider keys are read **only at runtime** from the environment variable named by a
  provider's `keyEnv`; they are never written to any tracked file and never logged. `galatea.config.json`
  is gitignored and holds only env-var *names* — never raw secrets. Keep your real config and your env
  out of version control.
- **World reach is owner-provisioned, default none.** A fresh instance reaches nothing in the world until
  you grant tools in `galatea.config.json`. Each grant is bounded by a `Capability` membrane, and the
  instance's own store is never grantable.
- **`run` and mounted `mcp` servers are UNCONFINED, by design (for now).** There is no OS-sandbox backend
  yet, so a shell command or a mounted MCP server runs with this process's full privileges and can reach
  the store. `run` therefore stays **off** until you explicitly set `"unconfined": true`, and you are
  warned at startup. Only enable it, and only mount MCP servers, on a machine where you accept arbitrary
  local code execution. The `fs` tools are path-bounded (symlinks resolved), but that is ergonomics and a
  best-effort in-process check — not a substitute for the OS sandbox.
- **Untrusted tool output.** A mounted server's results (text, images, structured content) are treated as
  untrusted input — bounded in size and surfaced as attributed, opaque tool results, never trusted as
  control input. They can still carry prompt-injection content; that is inherent to any tool result.

## Reporting a vulnerability

Please report privately, not in a public issue. Use GitHub's **private vulnerability reporting**
("Report a vulnerability" under the repository's Security tab) so a fix can land before disclosure.
Include the version/commit, the configuration (tools granted), and a minimal reproduction.
