namespace Galatea.Protocol

open System
open System.Text.Json
open System.Text.Json.Serialization
open System.Text.RegularExpressions
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow

type Profile =
    { name: string
      display_name: string option
      provider: string option
      model: string option
      reasoning_effort: string option
      permission_mode: SessionPermissionMode option
      tools: string list option
      raw_prompt: bool option
      system_prompt: string }

[<RequireQualifiedAccess; WireContract("operation", "kind", "id")>]
type ProfileRequest =
    | List
    | Get of name: string
    | Save of profile: Profile
    | Delete of name: string

[<RequireQualifiedAccess>]
type ProfileReply =
    | Listed of names: string list
    | Found of profile: Profile
    | Saved of profile: Profile
    | Deleted of name: string

module internal CollaborationChecks =
    let private identifier =
        Regex("^[a-zA-Z0-9][a-zA-Z0-9_-]{0,63}\\z", RegexOptions.CultureInvariant)

    let handle path (value: string) =
        check
            (identifier.IsMatch value
             && not (String.Equals(value, "all", StringComparison.OrdinalIgnoreCase)))
            (path + " must be a 1–64 character ASCII identifier and cannot be all.")
        |> Result.map (fun () -> value)

    let profileNamePattern = @"^[a-z0-9][a-z0-9_-]{0,63}(?![\s\S])"

    let private profileIdentifier =
        Regex(profileNamePattern, RegexOptions.CultureInvariant)

    let profileName path (value: string) =
        check
            (profileIdentifier.IsMatch value && value <> "all")
            (path + " must be a 1–64 character lowercase ASCII identifier and cannot be all.")
        |> Result.map (fun () -> value)

    let tools values =
        values
        |> traverseOption (fun names ->
            result {
                do! check (List.length names <= 4096) "$.tools has too many entries."

                for name in names do
                    let! _ = RequestChecks.identity "$.tools entry" name
                    ()

                do! check (Set.count (Set.ofList names) = List.length names) "$.tools has duplicate entries."
            })
        |> Result.map ignore

    let profile (profile: Profile) =
        result {
            let! _ = profileName "$.profile.name" profile.name
            let! _ = traverseOption (RequestChecks.identity "$.profile.display_name") profile.display_name
            do! RequestChecks.modelOptions profile.provider profile.model profile.reasoning_effort
            do! tools profile.tools
            do! RequestChecks.instructionText "$.profile.system_prompt" profile.system_prompt
            return profile
        }

    let sessionHandle profile selector id =
        profile
        |> Option.orElseWith (fun () -> selector |> Option.filter (fun name -> Result.isOk (handle "$.handle" name)))
        |> Option.defaultValue id

module Profile =
    let validate = CollaborationChecks.profile

module ProfileRequest =
    let validate request =
        result {
            match request with
            | ProfileRequest.Get name
            | ProfileRequest.Delete name ->
                let! _ = CollaborationChecks.profileName "$.name" name
                ()
            | ProfileRequest.Save profile ->
                let! _ = CollaborationChecks.profile profile
                ()
            | ProfileRequest.List -> ()

            return request
        }

    let decode root =
        HostJson.decode<ProfileRequest> root |> Result.bind validate

    let matches request reply =
        match request, reply with
        | ProfileRequest.List, ProfileReply.Listed _ -> true
        | ProfileRequest.Get name, ProfileReply.Found profile
        | ProfileRequest.Save { name = name }, ProfileReply.Saved profile -> name = profile.name
        | ProfileRequest.Delete name, ProfileReply.Deleted deleted -> name = deleted
        | _ -> false

[<RequireQualifiedAccess; JsonConverter(typeof<WireValueConverter>)>]
type ChannelKind =
    | Group
    | Dm

    member this.key = WireValues.key this

    static member parse value =
        WireValues.tryParse<ChannelKind> value
        |> ResultWorkflow.ofOption "is not a known channel kind."

    interface IWireValue<ChannelKind> with
        member this.key = this.key

        static member parse value = ChannelKind.parse value

[<RequireQualifiedAccess; JsonConverter(typeof<WireValueConverter>)>]
type ChannelActorKind =
    | Human
    | Session
    | System

    member this.key = WireValues.key this

    static member parse value =
        WireValues.tryParse<ChannelActorKind> value
        |> ResultWorkflow.ofOption "is not a known channel actor kind."

    interface IWireValue<ChannelActorKind> with
        member this.key = this.key

        static member parse value = ChannelActorKind.parse value

[<RequireQualifiedAccess>]
type ChannelMemberSpec =
    | Human of handle: string
    | Session of session_id: string * handle: string option
    | Profile of
        profile: string *
        workdir: string *
        handle: string option *
        provider: string option *
        model: string option *
        reasoning_effort: string option

type ChannelMember =
    { actor_kind: ChannelActorKind
      actor_id: string
      handle: string
      muted: bool
      last_seen_seq: int64
      joined_at: int64
      state: SessionRunState option
      question: QuestionSnapshot option }

type ChannelSnapshot =
    { channel_id: string
      kind: ChannelKind
      title: string
      ttl_budget: int
      coordinator: string option
      archived: bool
      created_at: int64
      updated_at: int64
      latest_seq: int64
      members: ChannelMember list }

type ChannelMessage =
    { channel_id: string
      seq: int64
      id: string
      sender_kind: ChannelActorKind
      sender_id: string
      session_id: string option
      handle: string
      content: string
      mentions: string list
      created_at: int64 }

type ChannelHistory =
    { channel_id: string
      messages: ChannelMessage list
      next_after: int64 option }

[<RequireQualifiedAccess; WireContract("operation", "kind", "id")>]
type ChannelRequest =
    | [<WireCase("list", "after", "page_size=16")>] List of after: string option * page_size: int
    | [<WireCase("create", "channel_kind", "title", "ttl_budget=6", "members=[]", "coordinator")>] Create of
        kind: ChannelKind *
        title: string *
        ttl_budget: int *
        members: ChannelMemberSpec list *
        coordinator: string option
    | Get of channel_id: string
    | Update of
        channel_id: string *
        title: string option *
        ttl_budget: int option *
        archived: bool option *
        coordinator: WirePatch<string>
    | Delete of channel_id: string
    | AddMember of channel_id: string * member_spec: ChannelMemberSpec
    | RemoveMember of channel_id: string * handle: string
    | SetMuted of channel_id: string * handle: string * muted: bool
    | Post of channel_id: string * handle: string option * content: string
    | Trigger of channel_id: string * handle: string
    | [<WireCase("history", "channel_id", "after=0", "page_size=16")>] History of
        channel_id: string *
        after: int64 *
        page_size: int
    | [<WireCase("subscribe", "channel_id?")>] Subscribe of channel_id: string option

[<RequireQualifiedAccess>]
type ChannelReply =
    | Listed of channels: ChannelSnapshot list * next_after: string option
    | Created of snapshot: ChannelSnapshot
    | Found of snapshot: ChannelSnapshot
    | Updated of snapshot: ChannelSnapshot
    | Deleted of channel_id: string
    | MemberAdded of snapshot: ChannelSnapshot
    | MemberRemoved of snapshot: ChannelSnapshot
    | Muted of snapshot: ChannelSnapshot
    | Posted of message: ChannelMessage
    | Triggered of channel_id: string * handle: string
    | History of page: ChannelHistory
    | Subscribed of snapshot: ChannelSnapshot option

module internal ChannelLimits =
    let maximumMembers = 16
    let defaultTtl = 6
    let defaultCoordinatorTtl = 24
    let maximumTtl = 128
    let maximumContentBytes = 16_384L
    let maximumPageSize = 16

    let initialTtl coordinated =
        if coordinated then defaultCoordinatorTtl else defaultTtl

    let coordinator kind handle =
        result {
            do! check (kind = ChannelKind.Group) "Only group channels can have a coordinator."
            return! CollaborationChecks.handle "$.coordinator" handle
        }

    let content text =
        check
            (not (RequestChecks.isBlank text)
             && (RequestChecks.utf8Length text
                 |> Option.exists (fun bytes -> int64 bytes <= maximumContentBytes)))
            "$.content must be nonempty and at most 16 KiB of UTF-8."

    let title text = RequestChecks.identity "$.title" text

    let ttl value =
        check (value >= 1 && value <= maximumTtl) "$.ttl_budget must be between 1 and 128."
        |> Result.map (fun () -> value)

module ChannelRequest =
    let private identify = RequestChecks.identity "$.channel_id"
    let private handle = CollaborationChecks.handle "$.handle"

    let private validateMember =
        function
        | ChannelMemberSpec.Human name -> handle name |> Result.map ignore
        | ChannelMemberSpec.Session(session, name) ->
            result {
                let! _ = RequestChecks.identity "$.session_id" session
                let! _ = traverseOption handle name
                return ()
            }
        | ChannelMemberSpec.Profile(profile, workdir, name, provider, model, effort) ->
            result {
                let! _ = CollaborationChecks.profileName "$.profile" profile
                let! _ = RequestChecks.nonBlank "$.workdir" workdir
                let! _ = traverseOption handle name
                do! RequestChecks.modelOptions provider model effort
            }

    let validate request =
        result {
            match request with
            | ChannelRequest.List(after, size) ->
                let! _ = traverseOption identify after
                let! _ = RequestChecks.size "$.page_size" 16 16 (Some(int64 size))
                ()
            | ChannelRequest.Create(kind, title, ttl, members, coordinator) ->
                let! _ = ChannelLimits.title title
                let! _ = traverseOption (ChannelLimits.coordinator kind) coordinator
                let! _ = ChannelLimits.ttl ttl
                do! check (members.Length <= ChannelLimits.maximumMembers) "$.members has too many entries."
                let! _ = traverse validateMember members
                ()
            | ChannelRequest.Update(channel, title, ttl, archived, coordinator) ->
                let! _ = identify channel
                let! _ = traverseOption ChannelLimits.title title
                let! _ = traverseOption ChannelLimits.ttl ttl
                let! _ = traverseOption (traverseOption (CollaborationChecks.handle "$.coordinator")) coordinator

                do!
                    check
                        (title.IsSome || ttl.IsSome || archived.IsSome || coordinator.IsSome)
                        "$.update requires a change."
            | ChannelRequest.Get channel
            | ChannelRequest.Delete channel ->
                let! _ = identify channel
                ()
            | ChannelRequest.AddMember(channel, memberSpec) ->
                let! _ = identify channel
                do! validateMember memberSpec
            | ChannelRequest.RemoveMember(channel, name)
            | ChannelRequest.SetMuted(channel, name, _)
            | ChannelRequest.Trigger(channel, name) ->
                let! _ = identify channel
                let! _ = handle name
                ()
            | ChannelRequest.Post(channel, name, content) ->
                let! _ = identify channel
                let! _ = traverseOption handle name
                do! ChannelLimits.content content
            | ChannelRequest.History(channel, after, size) ->
                let! _ = identify channel
                let! _ = RequestChecks.nonnegative "$.after" (Some after)
                let! _ = RequestChecks.size "$.page_size" 16 16 (Some(int64 size))
                ()
            | ChannelRequest.Subscribe channel ->
                let! _ = traverseOption identify channel
                ()

            return request
        }

    let normalize (root: JsonElement) request =
        (match request with
         | ChannelRequest.Create(kind, title, _, members, coordinator) when not (fst (root.TryGetProperty "ttl_budget")) ->
             ChannelRequest.Create(kind, title, ChannelLimits.initialTtl coordinator.IsSome, members, coordinator)
         | request -> request)
        |> validate

    let decode root =
        HostJson.decode<ChannelRequest> root |> Result.bind (normalize root)

    let matches request reply =
        match request, reply with
        | ChannelRequest.List _, ChannelReply.Listed _
        | ChannelRequest.Create _, ChannelReply.Created _ -> true
        | ChannelRequest.Get id, ChannelReply.Found snapshot
        | ChannelRequest.Update(id, _, _, _, _), ChannelReply.Updated snapshot
        | ChannelRequest.AddMember(id, _), ChannelReply.MemberAdded snapshot
        | ChannelRequest.RemoveMember(id, _), ChannelReply.MemberRemoved snapshot
        | ChannelRequest.SetMuted(id, _, _), ChannelReply.Muted snapshot -> id = snapshot.channel_id
        | ChannelRequest.Delete id, ChannelReply.Deleted deleted -> id = deleted
        | ChannelRequest.Post(id, _, _), ChannelReply.Posted message -> id = message.channel_id
        | ChannelRequest.Trigger(id, handle), ChannelReply.Triggered(channel, name) ->
            id = channel && String.Equals(handle, name, StringComparison.OrdinalIgnoreCase)
        | ChannelRequest.History(id, _, _), ChannelReply.History page -> id = page.channel_id
        | ChannelRequest.Subscribe channel, ChannelReply.Subscribed snapshot ->
            channel = Option.map (fun (snapshot: ChannelSnapshot) -> snapshot.channel_id) snapshot
        | _ -> false
