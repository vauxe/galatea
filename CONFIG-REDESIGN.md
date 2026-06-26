<!-- PROPOSAL — first-principles derivation of the on-disk layout (role / self / config) and the config-resolution
     model. NOT yet wired: today is the degenerate single-instance case (config + seed at cwd, store = arg | cwd/.galatea,
     no layering, no roles dir, no convention-derived store). This doc is the multi-instance / multi-project design.
     cc source checked (/Users/ada/cc-src) for the settings-merge mechanics; walk-up / extends-graph / root-marker
     considered and REJECTED as over-design. -->

# Layout & config, derived

## 0. Principle & scope
North star: the agent is **all-capable**, and **use-shaping lives at the edges** (seed, provisioning, capabilities, the honor bit) — so the on-disk layout is exactly those edges made concrete. This round: derive the **role / self / config** separation, a **convention-first** resolution (specify only *which role* + *which project*; derive the rest), and a small **fixed-stack** config merge (cc-style, not walk-up). Keep the kernel/store/memory invariants untouched.

## 1. Constraints (the facts that bear on layout)
- **F1 self = record** (A1 stateless): the durable self lives entirely in a per-self store.
- **F2 single writer**: concurrent writers of a record are concurrent selves → one process per store (store-lock); a running self is an *exclusive* store.
- **F3 clone-and-run / the code is everyone's**: code is shared and cloneable; a self is moved/forked by **copying its store**.
- **F4 role ≠ self**: the role (constitution + initial profile) is an owner-authored *given*, seeded once at genesis; the self diverges thereafter. One role can seed many selves.
- **F5 model is rented & swappable** (telos): the *character* is independent of which provider runs it.
- **F6 config is edge wiring; secrets never on disk**: config holds env-var **names** (`keyEnv`), not keys; it is the owner's per-deployment wiring, not core.
- **F7 the store is un-grantable** (`Capability.validate`): the ledger / seed / memory are never reachable by a world tool (the identity edge that does not move).

## 2. Invariants the layout must hold
- **I1** one store = one self = one writer (selves are separable; same self twice → the lock refuses the second).
- **I2** a store is **self-contained & lossless** (copying it = cloning the whole self).
- **I3** the role is **addressable & model-agnostic** (one role → many selves; no provider baked into it).
- **I4** code / role / self / config are **distinct artifacts**, not conflated.
- **I5** capability grants are validated **after** any merge (F7 still holds; the store stays un-grantable).

## 3. Derivation

**① Four artifacts, forced distinct** (I4, from F3/F4/F5/F6):
- **code** — shared, cloneable → the repo.
- **role** — a shared given, seeded once, model-agnostic → an addressable directory, **not** inside any store.
- **self (store)** — per-instance, single-writer, lossless → its own exclusive directory.
- **config** — edge wiring with secret *names*, not in the repo → separate from code *and* store.

**② The store is exclusive and self-contained** (I1+I2, from F1/F2): a store dir holds the entire self — `ledger.jsonl / snapshot.json / memory/ / blobs/ / outbox/ / wakes/ / lock` + the seed-copied `constitution`. Many concurrent selves = many store dirs. *(Already the design — § Persistence.)*

**③ Role is a named, model-agnostic bundle** (I3, from F4/F5): the role = `constitution.md` (+ `profile.md` / `skills/` / `faces/`). It carries **no provider/keys** — the same character must run on any model by config alone. Addressed by **name** (resolved to a central roles dir), or by path for an out-of-tree role.

**④ Config composes a shared base with per-context specifics, without duplication** (from F6 + "same role × many projects, capabilities per project"): one config-for-all can't fit per-project grants; duplicating a base in every project drifts. So config must **layer**. *(The need is forced; the mechanism — fixed cascade vs `extends` vs walk-up — is a judgment, §6.)*

**⑤ Paths are config keys; cwd is not load-bearing** (from ④): `role` / `store` / `skills` resolve through the merged config. cwd only locates the project; **no directory walk** (a walk makes identity *ambient* — a stray ancestor config could redirect the store/role; identity must not be ambient).

**⑥ Convention collapses most config** (the all-capable / least-config push): the only irreducible per-run inputs are **which role** and **which project**. Everything else is derived by convention, overridable when needed.

**⑦ Validate after merge** (I5+F7): whatever the layers/conventions resolve to, the store / its ancestors stay excluded from every grant.

## 4. The structure

```
# CODE — shared body (the repo; clone-and-run; no self, no secret)
galatea/  src/ mcp/ …

# OWNER SETUP — ~/.config/galatea/  (XDG config)
~/.config/galatea/
  config.json            # provider + keyEnv (set once; role-agnostic owner wiring)
  config.local.json      # gitignored: machine-specific / keyEnv overrides
  roles/<name>/          # a character (pure given, model-agnostic)
    constitution.md  profile.md  skills/  faces/<avatar>

# SELVES — ~/.local/state/galatea/  (XDG state; big mutable self, kept out of config backups)
~/.local/state/galatea/<role>/<sanitized-project>/   # ledger / snapshot / memory / blobs / outbox / wakes / lock / constitution

# PER-PROJECT OVERRIDE — optional, only when needed
<project>/galatea.config.json        # extra grants / model override (merged on top)
```

**Config stack** (cc-verified mechanics; low → high precedence, **later overrides earlier**):
`~/.config/galatea/config.json` → (optional `roles/<role>/config.json`, *non-provider* defaults only) → `<project>/galatea.config.json` → sibling `*.config.local.json` (gitignored) → CLI flags.
**Merge** (lodash `mergeWith` equivalent, confirmed in cc `settings.ts`): objects **deep-merge**; scalars — the more-specific wins; **arrays concat + dedup** (supplement). Then `Capability.validate`.

**Grants** (the `tools` array → a `Capability` membrane; bounds **world** reach only — the inward/self tools `recall`/`status`/`remember`/`revise`/`retire`/`wake`/`skill`/`spawn` are un-gateable):
- kinds: **`fs`** (`fs_read`/`fs_write`/`fs_edit`), **`run`** (a shell command), **`mcp`** (mount an external server).
- dimensions: `reads` / `writes` / `egress` (network; `[]` = deny) / `timeout` (+ run's `shell`/`shellArgs`, mcp's `command`/`args`).
- the store is **never** grantable (F7). *(Enforcement status: fs is really confined to granted dirs; `run` is an opt-in marker, OS-sandbox confinement deferred; `egress` allowlist defined, backend deferred.)*

## 5. Convention-over-config — the two inputs

Specify **role** + **project**; derive the rest (each overridable):

| derived | convention | why it holds |
|---|---|---|
| provider | `~/.config/galatea/config.json` | set once |
| role given | `~/.config/galatea/roles/<role>/` | by name |
| **store** | `~/.local/state/galatea/<role>/<sanitized-project>/` | keyed by (role, project): re-run same role+project = **continuity** (cc keys per-project the same way); different project = different self; same self twice → lock refuses |
| **working grant** | the project dir, read/write | you ran the agent *for* this project; the store is in the state dir (not under the project), so the grant doesn't contain it → `validate` passes |

→ **Common case: `galatea <role>` in a project dir = zero per-project config.** Write a `<project>/galatea.config.json` only to override (extra grant / different model). *(Safety: auto read/write of the project dir is a real default; honor-by-default + owner-trusted makes "run here ⇒ work here" reasonable; narrow it in config to restrict.)*

## 6. Forced / convention / judgment
- **Forced**: the four-artifact split (③); store exclusive & self-contained (②); role addressable & model-agnostic (③); config composes shared+specific without duplication (④); paths are config keys, cwd not load-bearing (⑤); validate after merge (⑦).
- **Convention (reduces config; overridable)**: store path derived from (role, project); the project dir auto-granted; a lone role used by default.
- **Judgment (cc-validated)**: a **small fixed stack** (not walk-up, not an `extends` graph, not a `root: true` marker — all rejected as over-design / ambient-identity risk); merge = deep-merge + scalar-override + array concat+dedup; the committed-vs-`.local` split.

## 7. Code delta (current → this)
- Today: `Program.fs` resolves config at `<cwd>/galatea.config.json`, seed at `<cwd>/seed`, store = `argv[0] | <cwd>/.galatea`; one file, no layering, no roles, no derived store.
- **`Config.fs`**: load the **fixed stack** (`~/.config/galatea/config.json` ⊕ `<project>/galatea.config.json` ⊕ `*.local.json` ⊕ CLI) with deep-merge / scalar-override / **array concat+dedup**; add `role` / `store` path keys (`skills` exists).
- **role resolution**: a bare name → `~/.config/galatea/roles/<name>/`; a path → literal.
- **convention defaults**: store ← `~/.local/state/galatea/<role>/<sanitized-project>/`; the project dir → an implicit `fs`+`run` grant (unless overridden); a lone/`default` role when unnamed.
- **CLI**: `--config` / `--role` / `--store` / `--project`.
- Genesis seeds from the resolved `role` dir (not cwd-fixed). `Capability.validate` runs on the merged grants. **Kernel / store / memory layers unchanged.**
- Degenerate single-instance (no `~/.config/galatea`, a `./galatea.config.json`, `./seed`, `./.galatea`) stays exactly today's behaviour.
