namespace Galatea.App

open System
open System.IO
open Galatea.Core
open Galatea.Runtime

// SQLite owns genesis. Files beside it are rebuildable projections for people and built-in tools; they never decide
// which seed belongs to an existing store.
module Genesis =

    [<Literal>]
    let private maxRoleFileBytes = 16 * 1024 * 1024

    let private readRequired (path: string) =
        if not (File.Exists path) then
            failwithf "no %s — the constitution is required to create a store" path

        BoundedIO.readUtf8File maxRoleFileBytes "role constitution" path

    let fromRole
        (roleIdentity: string)
        (projectIdentity: string)
        (roleDir: string)
        (createdAt: Instant)
        : GenesisRecord =
        let constitutionPath = Path.Combine(roleDir, "constitution.md")
        let constitution = readRequired constitutionPath
        let profilePath = Path.Combine(roleDir, "profile.md")

        let profile =
            if File.Exists profilePath then
                let value = BoundedIO.readUtf8File maxRoleFileBytes "role profile" profilePath
                if String.IsNullOrWhiteSpace value then None else Some value
            else
                None

        { roleIdentity = roleIdentity
          projectIdentity = projectIdentity
          constitutionSource = Path.GetFullPath constitutionPath
          constitution = constitution
          profileSource = profile |> Option.map (fun _ -> Path.GetFullPath profilePath)
          profile = profile
          createdAt = createdAt }

    // Every store has one immutable role/project identity. Callers opening an existing explicit store must first select
    // that identity from genesis; callers creating a store supply the new identity.
    let openOrCreate
        (roleIdentity: string)
        (projectIdentity: string)
        (roleDir: string)
        (dir: string)
        (createdAt: Instant)
        (admit: GenesisRecord -> unit)
        : GenesisRecord =
        match Store.readGenesis dir with
        | Some existing ->
            if
                existing.roleIdentity <> roleIdentity
                || existing.projectIdentity <> projectIdentity
            then
                failwith "the store identity does not match its recorded role and project"

            admit existing
            existing
        | None ->
            let created = fromRole roleIdentity projectIdentity roleDir createdAt
            admit created
            Store.createGenesis dir created
            created

    let core = GenesisRecord.core

    let private writeProjection (dir: string) (name: string) (text: string) =
        let path = Path.Combine(dir, name)
        // skip-if-identical: an unchanged projection is not rewritten (and never churns a temp file)
        let agrees =
            try
                File.Exists path
                && BoundedIO.readDirectUtf8File (max 1 (Utf8.byteCount text)) "genesis projection" path = text
            with _ ->
                false

        if not agrees then
            AtomicFile.writeUtf8Replacing path text

    let project (dir: string) (record: GenesisRecord) =
        writeProjection dir "constitution.md" record.constitution
