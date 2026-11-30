namespace Galatea.Protocol

open System
open System.IO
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

    let profile (profile: Profile) =
        result {
            let! _ = RequestChecks.profileName "$.profile.name" profile.name
            let! _ = traverseOption (RequestChecks.identity "$.profile.display_name") profile.display_name
            do! RequestChecks.modelOptions profile.provider profile.model profile.reasoning_effort
            do! RequestChecks.toolNames "$.tools" profile.tools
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
                let! _ = RequestChecks.profileName "$.name" name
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
type RoomMode =
    | Mention
    | Banter

    member this.key = WireValues.key this

    static member parse value =
        WireValues.tryParse<RoomMode> value |> ofOption "Unknown room mode."

    interface IWireValue<RoomMode> with
        member this.key = this.key
        static member parse value = RoomMode.parse value

[<RequireQualifiedAccess; JsonConverter(typeof<WireValueConverter>)>]
type RoomActorKind =
    | User
    | Agent
    | System

    member this.key = WireValues.key this

    static member parse value =
        WireValues.tryParse<RoomActorKind> value |> ofOption "Unknown room actor kind."

    interface IWireValue<RoomActorKind> with
        member this.key = this.key
        static member parse value = RoomActorKind.parse value

type InlineAgentSpec =
    { handle: string
      role_prompt: string option
      profile: string option
      chat_only: bool
      workdir: string option
      provider: string option
      model: string option
      reasoning_effort: string option }

[<RequireQualifiedAccess>]
type RoomMemberSpec =
    | ExistingSession of session_id: string * handle: string option
    | InlineAgent of spec: InlineAgentSpec

type RoomMember =
    { member_id: string
      session_id: string
      handle: string
      chat_only: bool
      muted: bool
      state: SessionRunState option
      pending_wakes: int
      turn_active: bool option
      question: QuestionSnapshot option }

type RoomSnapshot =
    { room_id: string
      title: string
      mode: RoomMode
      archived: bool
      created_at: int64
      updated_at: int64
      latest_seq: int64
      members: RoomMember list }

type RoomSummary =
    { room_id: string
      title: string
      mode: RoomMode
      archived: bool
      handles: string list
      updated_at: int64 }

module internal RoomSummary =
    let ofSnapshot (snapshot: RoomSnapshot) =
        { room_id = snapshot.room_id
          title = snapshot.title
          mode = snapshot.mode
          archived = snapshot.archived
          handles = List.map _.handle snapshot.members
          updated_at = snapshot.updated_at }

[<RequireQualifiedAccess; JsonConverter(typeof<WireValueConverter>)>]
type DeliveryIntent =
    | Auto
    | NoteOnly

type RoomMessage =
    { room_id: string
      seq: int64
      id: string
      sender_kind: RoomActorKind
      member_id: string option
      session_id: string option
      handle: string
      content: string
      created_at: int64 }

type RoomHistory =
    { room_id: string
      messages: RoomMessage list
      next_after: int64 option }

[<RequireQualifiedAccess>]
type RoomMemberEdit =
    | Remove of member_id: string
    | SetMuted of member_id: string * muted: bool

    member this.memberId =
        match this with
        | RoomMemberEdit.Remove id
        | RoomMemberEdit.SetMuted(id, _) -> id

type RoomEdit =
    { title: string option
      mode: RoomMode option
      archived: bool option
      additions: RoomMemberSpec list
      members: RoomMemberEdit list }

[<RequireQualifiedAccess; WireContract("operation", "kind", "id")>]
type RoomRequest =
    | List
    | Create of title: string * mode: RoomMode * members: RoomMemberSpec list
    | Edit of room_id: string * changes: RoomEdit
    | Delete of room_id: string
    | Post of room_id: string * content: string * delivery: DeliveryIntent
    | Continue of room_id: string
    | [<WireCase("history", "room_id", "after?")>] History of room_id: string * after: int64 option
    | [<WireCase("subscribe", "room_id?")>] Subscribe of room_id: string option

[<RequireQualifiedAccess>]
type RoomReply =
    | Listed of rooms: RoomSummary list
    | Saved of snapshot: RoomSnapshot
    | Deleted of room_id: string
    | Posted of message: RoomMessage
    | Continued of room_id: string
    | History of page: RoomHistory
    | Subscribed of snapshot: RoomSnapshot option

module internal RoomLimits =
    let maximumMembers = 16
    let maximumContentBytes = 16_384L
    let maximumRooms = 128
    let historyPageSize = 8

    let content text =
        check
            (not (RequestChecks.isBlank text)
             && (RequestChecks.utf8Length text
                 |> Option.exists (fun bytes -> int64 bytes <= maximumContentBytes)))
            "$.content must be nonempty and at most 16 KiB of UTF-8."

    let title text = RequestChecks.identity "$.title" text

module RoomRequest =
    let private identify = RequestChecks.identity "$.room_id"
    let private handle = CollaborationChecks.handle "$.handle"
    let private memberId = RequestChecks.identity "$.member_id"

    let private validateMember =
        function
        | RoomMemberSpec.ExistingSession(session, name) ->
            result {
                let! _ = RequestChecks.identity "$.session_id" session
                let! _ = traverseOption handle name
                return ()
            }
        | RoomMemberSpec.InlineAgent spec ->
            result {
                let! _ = handle spec.handle
                let! _ = traverseOption (RequestChecks.profileName "$.profile") spec.profile

                do!
                    check
                        (spec.profile.IsSome || spec.role_prompt.IsSome)
                        "$.role_prompt is required without a profile."

                let! _ = traverseOption (RequestChecks.nonBlank "$.workdir") spec.workdir

                do!
                    check
                        (spec.chat_only || (spec.workdir |> Option.exists Path.IsPathFullyQualified))
                        "$.workdir must be an absolute path for coding members."

                let! _ =
                    traverseOption
                        (RequestChecks.boundedText "$.role_prompt" ClientLimits.maxInstructionsUtf8Bytes)
                        spec.role_prompt

                do! RequestChecks.modelOptions spec.provider spec.model spec.reasoning_effort
            }

    let validate request =
        result {
            match request with
            | RoomRequest.List -> ()
            | RoomRequest.Create(title, _, members) ->
                let! _ = RoomLimits.title title
                do! check (members.Length <= RoomLimits.maximumMembers) "$.members has too many entries."
                let! _ = traverse validateMember members
                ()
            | RoomRequest.Edit(room, changes) ->
                let! _ = identify room
                let! _ = traverseOption RoomLimits.title changes.title
                do! check (changes.additions.Length <= RoomLimits.maximumMembers) "$.additions has too many entries."
                let ids = changes.members |> List.map _.memberId

                do!
                    check
                        (ids.Length <= RoomLimits.maximumMembers && List.distinct ids = ids)
                        "$.members must contain unique member IDs."

                let! _ = traverse memberId ids
                let! _ = traverse validateMember changes.additions
                ()
            | RoomRequest.Delete room
            | RoomRequest.Continue room ->
                let! _ = identify room
                ()
            | RoomRequest.Post(room, content, _) ->
                let! _ = identify room
                do! RoomLimits.content content
            | RoomRequest.History(room, after) ->
                let! _ = identify room
                let! _ = RequestChecks.nonnegative "$.after" after
                ()
            | RoomRequest.Subscribe room ->
                let! _ = traverseOption identify room
                ()

            return request
        }

    let matches request reply =
        match request, reply with
        | RoomRequest.List, RoomReply.Listed _
        | RoomRequest.Create _, RoomReply.Saved _ -> true
        | RoomRequest.Edit(id, _), RoomReply.Saved snapshot -> id = snapshot.room_id
        | RoomRequest.Delete id, RoomReply.Deleted deleted
        | RoomRequest.Continue id, RoomReply.Continued deleted -> id = deleted
        | RoomRequest.Post(id, _, _), RoomReply.Posted message -> id = message.room_id
        | RoomRequest.History(id, _), RoomReply.History page -> id = page.room_id
        | RoomRequest.Subscribe room, RoomReply.Subscribed snapshot ->
            room = Option.map (fun (row: RoomSnapshot) -> row.room_id) snapshot
        | _ -> false
