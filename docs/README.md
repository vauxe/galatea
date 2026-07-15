# Design Notes

Long-form design notes live here so the repository root can stay focused on
quick start, project status, and contributor policy.

Read [../ARCHITECTURE.md](../ARCHITECTURE.md) first when a term is unclear.
That file owns cross-cutting invariants; notes here add only subsystem-specific
mechanics. They describe current behavior unless a section is explicitly marked
deferred. [README.md](../README.md#current-status) tracks implementation status.

## Notes

- [layout-and-config.md](layout-and-config.md) - role, project, config, seed,
  and store layout.
- [memory.md](memory.md) - semantic-history recall, curated memory, overflow,
  and rebuild design.
- [sandbox.md](sandbox.md) - the current unconfined-process trust boundary and
  the evidence rules any future sandbox backend must satisfy.
