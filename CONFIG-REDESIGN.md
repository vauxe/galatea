<!-- PROPOSAL — on-disk layout (role / self / config) + config resolution. Not yet wired; today's single-instance
     (config + seed at cwd, store = argv | cwd/.galatea) is the degenerate case. cc settings-merge checked in cc-src;
     walk-up / extends-graph / root-marker rejected (over-design + ambient-identity risk). -->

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
  config.json   config.local.json        # provider + keyEnv (set once); .local gitignored
  roles/<name>/ constitution.md profile.md skills/ faces/
~/.local/state/galatea/<role>/<sanitized-project>/   # the self (XDG state)
<project>/galatea.config.json            # optional per-project override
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
| working grant | the project dir, read/write (store is in the state dir, so the grant can't contain it) |

Common case = **zero per-project config** (`galatea <role>` in a dir). Write `<project>/galatea.config.json` only to override (extra grant / different model).

## 6. Grants (the `tools` array → a `Capability`)
Kinds **`fs` / `run` / `mcp`**; dimensions `reads` / `writes` / `egress` (`[]` = deny) / `timeout` (+ run `shell`, mcp `command`/`args`). Bounds **world** reach only — inward/self tools (`recall`/`status`/`remember`/`revise`/`retire`/`wake`/`skill`/`spawn`) are un-gateable. Store never grantable. *(fs confined; `run` opt-in, OS-sandbox deferred; `egress` backend deferred.)*

## 7. Forced / convention / judgment
- **Forced**: four-artifact split · store exclusive & self-contained · role addressable & model-agnostic · config composes shared+specific without duplication · paths are config keys, cwd not load-bearing · validate after merge.
- **Convention (overridable)**: store path from (role, project) · project dir auto-granted · a lone role used by default.
- **Judgment (cc-validated)**: a small fixed stack (not walk-up/`extends`/`root:true`) · deep-merge + scalar-override + array concat+dedup · committed-vs-`.local` split.

## 8. Code delta
- `Config.fs`: load the fixed stack with deep-merge / scalar-override / array concat+dedup; add `role` / `store` path keys (`skills` exists). role name → `~/.config/galatea/roles/<name>/`, a path → literal.
- Convention defaults: store ← `~/.local/state/galatea/<role>/<sanitized-project>/`; project dir → implicit `fs`+`run` grant; lone/`default` role when unnamed.
- `Program.fs`: resolve via the merged config; `--config` / `--role` / `--store` / `--project`; genesis seeds from the resolved role dir; `validate` on the merged grants. Kernel / store / memory unchanged.
- With no `~/.config/galatea` layer and no per-project override, resolution falls back to today's cwd-relative paths (`./galatea.config.json`, `./seed`, `./.galatea`) — current behaviour, unchanged.
