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

[<RequireQualifiedAccess>]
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

module ProfileWire =
    type List =
        { kind: string
          id: string
          operation: string }

    type Named =
        { kind: string
          id: string
          operation: string
          name: string }

    type Save =
        { kind: string
          id: string
          operation: string
          profile: Profile }

module ProfileRequest =
    let decode root =
        let named make root =
            StrictJson.decodeElement<ProfileWire.Named> root
            |> Result.bind (fun wire -> CollaborationChecks.profileName "$.name" wire.name)
            |> Result.map make

        StrictJson.decodeTaggedElement
            "operation"
            [ "list",
              StrictJson.decodeElement<ProfileWire.List>
              >> Result.map (fun _ -> ProfileRequest.List)
              "get", named ProfileRequest.Get
              "delete", named ProfileRequest.Delete
              "save",
              StrictJson.decodeElement<ProfileWire.Save>
              >> Result.bind (fun wire -> CollaborationChecks.profile wire.profile)
              >> Result.map ProfileRequest.Save ]
            root

    let encode id request =
        let kind = "profile"

        let named operation name =
            HostJson.serialize (
                { kind = kind
                  id = id
                  operation = operation
                  name = name }
                : ProfileWire.Named
            )

        match request with
        | ProfileRequest.List ->
            HostJson.serialize (
                { kind = kind
                  id = id
                  operation = "list" }
                : ProfileWire.List
            )
        | ProfileRequest.Get name -> named "get" name
        | ProfileRequest.Delete name -> named "delete" name
        | ProfileRequest.Save profile ->
            HostJson.serialize (
                { kind = kind
                  id = id
                  operation = "save"
                  profile = profile }
                : ProfileWire.Save
            )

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

    member this.key =
        match this with
        | ChannelKind.Group -> "group"
        | ChannelKind.Dm -> "dm"

    static member parse value =
        match value with
        | "group" -> Ok ChannelKind.Group
        | "dm" -> Ok ChannelKind.Dm
        | _ -> Error "is not a known channel kind."

    interface IWireValue<ChannelKind> with
        member this.key = this.key

        static member parse value = ChannelKind.parse value

[<RequireQualifiedAccess; JsonConverter(typeof<WireValueConverter>)>]
type ChannelActorKind =
    | Human
    | Session
    | System

    member this.key =
        match this with
        | ChannelActorKind.Human -> "human"
        | ChannelActorKind.Session -> "session"
        | ChannelActorKind.System -> "system"

    static member parse value =
        match value with
        | "human" -> Ok ChannelActorKind.Human
        | "session" -> Ok ChannelActorKind.Session
        | "system" -> Ok ChannelActorKind.System
        | _ -> Error "is not a known channel actor kind."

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

[<RequireQualifiedAccess>]
type ChannelRequest =
    | List of after: string option * page_size: int
    | Create of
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
        coordinator: string option option
    | Delete of channel_id: string
    | AddMember of channel_id: string * member_spec: ChannelMemberSpec
    | RemoveMember of channel_id: string * handle: string
    | SetMuted of channel_id: string * handle: string * muted: bool
    | Post of channel_id: string * handle: string option * content: string
    | Trigger of channel_id: string * handle: string
    | History of channel_id: string * after: int64 * page_size: int
    | Subscribe of channel_id: string option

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

module ChannelWire =
    type List =
        { kind: string
          id: string
          operation: string
          after: string option
          page_size: int option }

    type Create =
        { kind: string
          id: string
          operation: string
          channel_kind: ChannelKind
          title: string
          ttl_budget: int option
          members: ChannelMemberSpec list option
          coordinator: string option }

    type Target =
        { kind: string
          id: string
          operation: string
          channel_id: string }

    type Update =
        { kind: string
          id: string
          operation: string
          channel_id: string
          title: string option
          ttl_budget: int option
          archived: bool option
          [<JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)>]
          coordinator: JsonElement }

    type AddMember =
        { kind: string
          id: string
          operation: string
          channel_id: string
          member_spec: ChannelMemberSpec }

    type Handle =
        { kind: string
          id: string
          operation: string
          channel_id: string
          handle: string }

    type SetMuted =
        { kind: string
          id: string
          operation: string
          channel_id: string
          handle: string
          muted: bool }

    type Post =
        { kind: string
          id: string
          operation: string
          channel_id: string
          handle: string option
          content: string }

    type History =
        { kind: string
          id: string
          operation: string
          channel_id: string
          after: int64 option
          page_size: int option }

    type Subscribe =
        { kind: string
          id: string
          operation: string
          [<JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)>]
          channel_id: JsonElement }

module ChannelRequest =
    let private identify = RequestChecks.identity "$.channel_id"
    let private handle = CollaborationChecks.handle "$.handle"

    let private pageSize value =
        RequestChecks.size
            "$.page_size"
            ChannelLimits.maximumPageSize
            ChannelLimits.maximumPageSize
            (Option.map int64 value)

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

    let decode root =
        let list root =
            result {
                let! wire = StrictJson.decodeElement<ChannelWire.List> root
                let! after = traverseOption identify wire.after
                let! size = pageSize wire.page_size
                return ChannelRequest.List(after, size)
            }

        let create root =
            result {
                let! wire = HostJson.decode<ChannelWire.Create> root
                let! title = ChannelLimits.title wire.title
                let! coordinator = traverseOption (ChannelLimits.coordinator wire.channel_kind) wire.coordinator

                let! ttl = ChannelLimits.ttl (defaultArg wire.ttl_budget (ChannelLimits.initialTtl coordinator.IsSome))
                let members = defaultArg wire.members []
                do! check (members.Length <= ChannelLimits.maximumMembers) "$.members has too many entries."
                let! _ = traverse validateMember members
                return ChannelRequest.Create(wire.channel_kind, title, ttl, members, coordinator)
            }

        let target make root =
            StrictJson.decodeElement<ChannelWire.Target> root
            |> Result.bind (fun wire -> identify wire.channel_id |> Result.map make)

        let update root =
            result {
                let! wire = StrictJson.decodeElement<ChannelWire.Update> root
                let! channel = identify wire.channel_id
                let! title = traverseOption ChannelLimits.title wire.title
                let! ttl = traverseOption ChannelLimits.ttl wire.ttl_budget

                let! coordinator =
                    match wire.coordinator.ValueKind with
                    | JsonValueKind.Undefined -> Ok None
                    | JsonValueKind.Null -> Ok(Some None)
                    | _ ->
                        RequestChecks.optionalText "$.coordinator" wire.coordinator
                        |> Result.bind (traverseOption (CollaborationChecks.handle "$.coordinator"))
                        |> Result.map Some

                do!
                    check
                        (title.IsSome || ttl.IsSome || wire.archived.IsSome || coordinator.IsSome)
                        "$.update requires a change."

                return ChannelRequest.Update(channel, title, ttl, wire.archived, coordinator)
            }

        let add root =
            result {
                let! wire = HostJson.decode<ChannelWire.AddMember> root
                let! channel = identify wire.channel_id
                do! validateMember wire.member_spec
                return ChannelRequest.AddMember(channel, wire.member_spec)
            }

        let named make root =
            result {
                let! wire = StrictJson.decodeElement<ChannelWire.Handle> root
                let! channel = identify wire.channel_id
                let! name = handle wire.handle
                return make channel name
            }

        let mute root =
            result {
                let! wire = StrictJson.decodeElement<ChannelWire.SetMuted> root
                let! channel = identify wire.channel_id
                let! name = handle wire.handle
                return ChannelRequest.SetMuted(channel, name, wire.muted)
            }

        let post root =
            result {
                let! wire = StrictJson.decodeElement<ChannelWire.Post> root
                let! channel = identify wire.channel_id
                let! name = traverseOption handle wire.handle
                do! ChannelLimits.content wire.content
                return ChannelRequest.Post(channel, name, wire.content)
            }

        let history root =
            result {
                let! wire = StrictJson.decodeElement<ChannelWire.History> root
                let! channel = identify wire.channel_id
                let! after = RequestChecks.nonnegative "$.after" wire.after
                let! size = pageSize wire.page_size
                return ChannelRequest.History(channel, defaultArg after 0L, size)
            }

        let subscribe root =
            result {
                let! wire = StrictJson.decodeElement<ChannelWire.Subscribe> root
                let! target = RequestChecks.optionalText "$.channel_id" wire.channel_id
                let! channel = traverseOption identify target
                return ChannelRequest.Subscribe channel
            }

        StrictJson.decodeTaggedElement
            "operation"
            [ "list", list
              "create", create
              "get", target ChannelRequest.Get
              "update", update
              "delete", target ChannelRequest.Delete
              "add_member", add
              "remove_member", named (fun c h -> ChannelRequest.RemoveMember(c, h))
              "set_muted", mute
              "post", post
              "trigger", named (fun c h -> ChannelRequest.Trigger(c, h))
              "history", history
              "subscribe", subscribe ]
            root

    let encode id request =
        let kind = "channel"

        let target operation channel =
            HostJson.serialize (
                { kind = kind
                  id = id
                  operation = operation
                  channel_id = channel }
                : ChannelWire.Target
            )

        let named operation channel handle =
            HostJson.serialize (
                { kind = kind
                  id = id
                  operation = operation
                  channel_id = channel
                  handle = handle }
                : ChannelWire.Handle
            )

        match request with
        | ChannelRequest.List(after, size) ->
            HostJson.serialize (
                { kind = kind
                  id = id
                  operation = "list"
                  after = after
                  page_size = Some size }
                : ChannelWire.List
            )
        | ChannelRequest.Create(channelKind, title, ttl, members, coordinator) ->
            HostJson.serialize (
                { kind = kind
                  id = id
                  operation = "create"
                  channel_kind = channelKind
                  title = title
                  ttl_budget = Some ttl
                  members = Some members
                  coordinator = coordinator }
                : ChannelWire.Create
            )
        | ChannelRequest.Get channel -> target "get" channel
        | ChannelRequest.Update(channel, title, ttl, archived, coordinator) ->
            HostJson.serialize (
                { kind = kind
                  id = id
                  operation = "update"
                  channel_id = channel
                  title = title
                  ttl_budget = ttl
                  archived = archived
                  coordinator =
                    coordinator
                    |> Option.map HostJson.serializeToElement
                    |> Option.defaultValue Unchecked.defaultof<JsonElement> }
                : ChannelWire.Update
            )
        | ChannelRequest.Delete channel -> target "delete" channel
        | ChannelRequest.AddMember(channel, memberSpec) ->
            HostJson.serialize (
                { kind = kind
                  id = id
                  operation = "add_member"
                  channel_id = channel
                  member_spec = memberSpec }
                : ChannelWire.AddMember
            )
        | ChannelRequest.RemoveMember(channel, name) -> named "remove_member" channel name
        | ChannelRequest.SetMuted(channel, name, muted) ->
            HostJson.serialize (
                { kind = kind
                  id = id
                  operation = "set_muted"
                  channel_id = channel
                  handle = name
                  muted = muted }
                : ChannelWire.SetMuted
            )
        | ChannelRequest.Post(channel, name, content) ->
            HostJson.serialize (
                { kind = kind
                  id = id
                  operation = "post"
                  channel_id = channel
                  handle = name
                  content = content }
                : ChannelWire.Post
            )
        | ChannelRequest.Trigger(channel, name) -> named "trigger" channel name
        | ChannelRequest.History(channel, after, size) ->
            HostJson.serialize (
                { kind = kind
                  id = id
                  operation = "history"
                  channel_id = channel
                  after = Some after
                  page_size = Some size }
                : ChannelWire.History
            )
        | ChannelRequest.Subscribe channel ->
            HostJson.serialize (
                { kind = kind
                  id = id
                  operation = "subscribe"
                  channel_id =
                    channel
                    |> Option.map HostJson.serializeToElement
                    |> Option.defaultValue Unchecked.defaultof<JsonElement> }
                : ChannelWire.Subscribe
            )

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
