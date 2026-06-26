<!-- On-disk layout (role / self / config) + config resolution. WIRED: Config.fs (mergeLayers + the Layout module)
     and Program.fs (parseArgs, the merged stack, store derivation, seed from the role dir). The single-instance cwd
     layout (config + seed at cwd, store = argv | cwd/.galatea) is the degenerate fallback. cc settings-merge checked
     in cc-src; walk-up / extends-graph / root-marker rejected (over-design + ambient-identity risk). -->

# Layout & config, derived

## 1. Constraints → invariants
- self = record (A1) · one writer per store (store-lock) · clone-and-run = copy a store · role ≠ self (seeded once, shared) · model swappable ⇒ role model-agnostic · config is edge wiring (keyEnv *names*, no secrets) · store un-grantable.
- **Invariants**: one store = one self = one writer · a store is self-contained & lossless · role is addressable & model-agnostic · code / role / self / config are distinct · grants validated **after** merge.

## 2. Four artifacts (forced distinct)
- **code** — the repo (shared, cloneable).
- **role** — `~/.config/galatea/roles/<name>/`: `constitution.md` (+ `profile.md` / `skills/` / `faces/`). Owner's given, **model-agnostic** (no provider/keys), referenced by name (a path = literal).
- **self (store)** — per-instance dir, exclusive, lossless: `ledger / snapshot / memory / blobs / outbox / wakes / lock` + seed-copied `constitution`.
- **config** — owner edge wiring (provider, grants, path keys), a small fixed stack.

## 3. Layout
```
galatea/                                 # code (repo)
~/.config/galatea/
  config.json   config.local.json        # provider + keyEnv (set once); outside any repo. .local = machine-specific
  roles/<name>/ constitution.md profile.md skills/ faces/
~/.local/state/galatea/<role>/<sanitized-project>/   # the self (XDG state)
<project>/galatea.config.json            # optional per-project override (its .local sibling is gitignored)
```

## 4. Config stack (cc-verified; later overrides earlier)
`~/.config/galatea/config.json` → `<project>/galatea.config.json` → `*.config.local.json` → CLI.
Merge: objects **deep-merge** · scalars **more-specific wins** · arrays **concat + dedup**. Then `Capability.validate`. No walk-up, no `extends`, no `root:true`.

## 5. Convention-first — name a role + a project; derive the rest
| derived | convention |
|---|---|
| provider | `~/.config/galatea/config.json` |
| role | `~/.config/galatea/roles/<role>/` |
| store | `~/.local/state/galatea/<role>/<sanitized-project>/` — per (role, project): re-run = continuity; other project = other self; same self twice → lock refuses |
| world reach | **none by convention** — granted ONLY by the `tools` config (the default-none floor holds). The state-dir store means a project-dir grant you *do* write can't contain the store, but no grant is auto-derived. |

Common case = **zero per-project config** for store / role / provider (`galatea <role>` in a dir derives them). World reach stays explicit: add a `tools` grant in `<project>/galatea.config.json` to let it touch the project (or to switch model).

## 6. Grants (the `tools` array → a `Capability`)
Kinds **`fs` / `run` / `mcp`**; dimensions `reads` / `writes` / `egress` (`[]` = deny) / `timeout` (+ run `shell`, mcp `command`/`args`). Bounds **world** reach only — inward/self tools (`recall`/`status`/`remember`/`revise`/`retire`/`wake`/`skill`/`spawn`) are un-gateable. Store never grantable. *(fs confined; `run` opt-in, OS-sandbox deferred; `egress` backend deferred.)*

## 7. Forced / convention / judgment
- **Forced**: four-artifact split · store exclusive & self-contained · role addressable & model-agnostic · config composes shared+specific without duplication · paths are config keys, cwd not load-bearing · validate after merge.
- **Convention (overridable)**: store path from (role, project) · a lone (or `default`) role used by default. World reach is NOT auto-granted — the default-none floor wins over convenience.
- **Judgment (cc-validated)**: a small fixed stack (not walk-up/`extends`/`root:true`) · deep-merge + scalar-override + array concat+dedup · committed-vs-`.local` split.

## 8. Code (implemented)
- `Config.fs` — `mergeLayers` merges the JSONC stack (deep-merge / scalar-override / array concat+dedup) into one JSON the existing tolerant parsers consume; `mergeFiles` reads the stack tolerantly. The `Layout` module derives paths: XDG config/state homes, `roleNameAndDir` (a bare name → `<configHome>/roles/<name>/`, a path → literal), `sanitizeProject`, `derivedStore`.
- `Program.fs` — `parseArgs` splits `--config` / `--role` / `--store` / `--project` from a back-compat positional store. Resolution: project = `--project` | cwd; role = `--role` | a lone role under `roles/` | `default` | else `<cwd>/seed`; store = `--store` | a positional | `derivedStore role project` | `<cwd>/.galatea`. The config stack merges `<configHome>/config.json` → `<project>/galatea.config.json` → the `.local` of each → `--config`. Genesis seeds the constitution / `profile.md` / `skills/` from the resolved role dir; grants validate against the store as before (a project-dir grant is valid only because the store now lives in the state dir). Kernel / store / memory unchanged.
- **No auto-grant** — world reach is the `tools` config alone (§5).
- Fallback: no `<configHome>` layer and no per-project override → the cwd-relative paths, unchanged.
- Limitation: the project is keyed by its normalized absolute path (symlink spelling matters — `/var/x` vs `/private/var/x` key distinct stores), matching cc; not symlink-canonicalized.
