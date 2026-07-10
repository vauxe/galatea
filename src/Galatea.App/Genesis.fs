namespace Galatea.App

open System
open System.IO
open System.Text
open Galatea.Core
open Galatea.Runtime

// SQLite owns genesis. Files beside it are rebuildable projections for people and product tools; they never decide
// which seed belongs to an existing store.
module Genesis =

    let private digest (text: string) =
        Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes text)
        |> Array.map (fun b -> b.ToString "x2")
        |> String.concat ""
        |> Digest

    let private readRequired (path: string) =
        if not (File.Exists path) then
            failwithf "no %s — the constitution is required to create a store" path

        File.ReadAllText path

    let fromRole
        (roleIdentity: string)
        (projectIdentity: string)
        (roleDir: string)
        (createdAt: Instant)
        : GenesisAuthority =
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
          constitutionDigest = digest constitution
          profileSource = profile |> Option.map (fun _ -> Path.GetFullPath profilePath)
          profile = profile
          profileDigest = profile |> Option.map digest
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
        (admit: GenesisAuthority -> unit)
        : GenesisAuthority =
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

    let frame (authority: GenesisAuthority) (pinned: ContentPart list) : Genesis =
        { constitution = [ Text authority.constitution ]
          pinned = pinned }

    let private writeProjection (dir: string) (name: string) (text: string) =
        let path = Path.Combine(dir, name)

        if not (File.Exists path) || File.ReadAllText path <> text then
            let tmp = Path.Combine(dir, "." + name + "." + Guid.NewGuid().ToString "N" + ".tmp")

            try
                use stream =
                    new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None)

                let bytes = Encoding.UTF8.GetBytes text
                stream.Write(bytes, 0, bytes.Length)
                stream.Flush true
                stream.Dispose()
                File.Move(tmp, path, true)
            finally
                if File.Exists tmp then
                    File.Delete tmp

    let project (dir: string) (authority: GenesisAuthority) =
        writeProjection dir "constitution.md" authority.constitution
