namespace Galatea.App

open System
open System.IO
open Galatea.Core
open Galatea.Runtime

// SQLite owns genesis. Files beside it are rebuildable projections for people and built-in tools; they never decide
// which seed belongs to an existing store.
module Genesis =

    let private readRequired (path: string) =
        if not (File.Exists path) then
            failwithf "no %s — the constitution is required to create a store" path

        File.ReadAllText path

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
                let value = File.ReadAllText profilePath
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

    // A derived store must match the complete identities encoded by its path. An explicit store is owner-selected:
    // once created, its recorded genesis stays authoritative even if another role argument is supplied later.
    let openOrCreate
        (verifyIdentity: bool)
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
                verifyIdentity
                && (existing.roleIdentity <> roleIdentity
                    || existing.projectIdentity <> projectIdentity)
            then
                failwith "the derived store identity does not match its recorded role and project"

            admit existing
            existing
        | None ->
            let created = fromRole roleIdentity projectIdentity roleDir createdAt
            admit created
            Store.createGenesis dir created State.initial
            created

    let core (record: GenesisRecord) : Genesis =
        { constitution = [ Text record.constitution ] }

    let private writeProjection (dir: string) (name: string) (text: string) =
        let path = Path.Combine(dir, name)
        // skip-if-identical: an unchanged projection is not rewritten (and never churns a temp file)
        if not (File.Exists path) || File.ReadAllText path <> text then
            AtomicFile.writeUtf8Replacing path text

    let project (dir: string) (record: GenesisRecord) =
        writeProjection dir "constitution.md" record.constitution
