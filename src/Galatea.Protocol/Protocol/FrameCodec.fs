module internal Galatea.Protocol.FrameCodec

open System
open System.Collections.Generic
open System.Runtime.CompilerServices
open System.Runtime.InteropServices
open System.Text.Json
open Galatea.App.Common
open ProtocolFields
open ProtocolCodecs

module J = JsonCodec

let version = 7

[<Struct; NoEquality; NoComparison>]
type private Name =
    {
        raw: string
        encoded: JsonEncodedText
    }

let private name raw =
    {
        raw = raw
        encoded = JsonEncodedText.Encode(raw: string)
    }

let private versionName = name "v"
let private typeName = name "type"
let private idName = name "id"
let private opName = name "op"
let private argsName = name "args"
let private eventName = name "event"
let private dataName = name "data"
let private resultName = name "result"
let private errorName = name "error"
let private sessionName = name "session"
let private sessionIdName = name "session_id"
let private canonicalIdName = name "canonical_id"
let private targetName = name "target"
let private workdirName = name "workdir"
let private questionName = name "question"
let private textName = name "text"
let private attachmentsName = name "attachments"
let private contextOnlyName = name "context_only"
let private requireIdleName = name "require_idle"
let private idleOverridesName = name "idle_overrides"
let private jsonSchemaName = name "json_schema"
let private cursorName = name "cursor"
let private pageSizeName = name "page_size"
let private forceName = name "force"
let private afterName = name "after"
let private reasoningName = name "reasoning"
let private inputName = name "input"
let private instanceName = name "instance"
let private indexName = name "index"
let private groupIdName = name "group_id"
let private detailName = name "detail"
let private itemsName = name "items"
let private sequenceName = name "sequence"
let private worktreeName = name "worktree"
let private answerName = name "answer"
let private statusName = name "status"
let private deletedCountName = name "deleted_count"
let private codeName = name "code"

let private writeName w field = J.writeName w field.raw field.encoded

let private writeField w field codec value =
    writeName w field
    J.encode codec w value

let private writeOptional w field codec value =
    match value with
    | Some value -> writeField w field codec value
    | None -> ()

let private writeTag (w: Utf8JsonWriter) field (tag: string) =
    if isNull w.Options.Encoder then
        w.WriteString(field.encoded, tag)
    else
        w.WriteString(field.raw, tag)

[<Struct; NoEquality; NoComparison>]
type private Member =
    {
        value: JsonElement voption
        position: int
    }

[<Literal>]
let private memberCapacity = 11

[<Struct; NoEquality; NoComparison; InlineArray(memberCapacity)>]
type private Members =
    val mutable first: Member

let private memberSpan (members: byref<Members>) count =
    MemoryMarshal.CreateSpan(&members.first, memberCapacity).Slice(0, count)

let private fieldIndex (names: Name array) (property: JsonProperty) =
    let mutable index = 0

    while index < names.Length
          && not (property.NameEquals names[index].encoded.EncodedUtf8Bytes) do
        index <- index + 1

    index

let private repeatedUnknown path names (element: JsonElement) firstUnknown firstPosition stopPosition =
    let mutable first = firstUnknown
    let mutable others: HashSet<string> | null = null
    let mutable failure = ValueNone
    let mutable properties = element.EnumerateObject()
    let mutable position = 0

    // The first scan already checked every property name in this prefix.
    while position < stopPosition && failure.IsNone && properties.MoveNext() do
        let property = properties.Current

        if position > firstPosition && fieldIndex names property = names.Length then
            failure <- J.storeUnknown path property &first &others

        position <- position + 1

    failure

[<Struct; IsByRefLike>]
type private ObjectReader
    (
        path: string,
        names: Name array,
        members: ReadOnlySpan<Member>,
        repeated: int,
        structuralError: J.DecodeError voption,
        structuralPosition: int,
        firstUnknown: string | null,
        unknownPosition: int,
        unknownCount: int,
        element: JsonElement
    ) =

    member _.Unique(index) =
        if repeated &&& (1 <<< index) = 0 then
            members[index].value
        else
            ValueNone

    member this.UniqueText(index) =
        match this.Unique index with
        | ValueSome element -> StrictJson.text element
        | ValueNone -> None

    member _.Shape(allowed) =
        let duplicate =
            if unknownCount >= 2 then
                repeatedUnknown path names element firstUnknown unknownPosition structuralPosition
            else
                ValueNone

        match duplicate, structuralError with
        | ValueSome _, _ -> duplicate
        | ValueNone, ValueSome _ -> structuralError
        | ValueNone, ValueNone ->
            let mutable unknown = firstUnknown
            let mutable position = unknownPosition

            if allowed <> -1 then
                for index = 0 to names.Length - 1 do
                    let found = members[index]

                    if allowed &&& (1 <<< index) = 0 && found.value.IsSome && found.position < position then
                        unknown <- names[index].raw
                        position <- found.position

            match unknown with
            | null -> ValueNone
            | key ->
                ValueSome(
                    J.atProperty
                        path
                        key
                        {
                            path = ""
                            message = "is not a known field"
                        }
                )

    member _.Read(index, codec, failure: byref<J.DecodeError voption>) =
        J.readPresent path names[index].raw codec members[index].value &failure

    member _.Optional(index, codec, failure: byref<J.DecodeError voption>) =
        J.readOptional path names[index].raw codec members[index].value &failure

    member _.Require(index, failure: byref<J.DecodeError voption>) =
        J.checkRequired path names[index].raw members[index].value &failure

let private scan path (names: Name array) (members: Span<Member>) discriminators (e: JsonElement) =
    let mutable structuralError: J.DecodeError voption = ValueNone
    let mutable structuralPosition = Int32.MaxValue
    let mutable firstUnknown: string | null = null
    let mutable otherUnknown: HashSet<string> | null = null
    let mutable unknownPosition = Int32.MaxValue
    let mutable unknownCount = 0
    let mutable repeated = 0

    if e.ValueKind <> JsonValueKind.Object then
        structuralError <-
            ValueSome
                {
                    path = path
                    message = "must be an object"
                }
    else
        let mutable properties = e.EnumerateObject()
        let mutable position = 0

        // Dispatch still needs the unique discriminator when an earlier member is invalid.
        while (discriminators <> 0 || structuralError.IsNone) && properties.MoveNext() do
            let property = properties.Current

            if not (StrictJson.validPropertyName property) then
                if structuralError.IsNone then
                    structuralError <- J.invalidPropertyName path
                    structuralPosition <- position
            else
                let index = fieldIndex names property

                if index = names.Length then
                    if structuralError.IsNone then
                        if isNull firstUnknown then
                            unknownPosition <- position

                        if discriminators = 0 then
                            structuralError <- J.storeUnknown path property &firstUnknown &otherUnknown
                        else
                            unknownCount <- unknownCount + 1

                            if isNull firstUnknown then
                                firstUnknown <- property.Name
                elif structuralError.IsNone || discriminators &&& (1 <<< index) <> 0 then
                    if members[index].value.IsSome then
                        repeated <- repeated ||| (1 <<< index)

                        if structuralError.IsNone then
                            structuralError <-
                                ValueSome(J.atProperty path names[index].raw { path = ""; message = "is repeated" })

                            structuralPosition <- position
                    else
                        members[index] <-
                            {
                                value = ValueSome property.Value
                                position = position
                            }

            position <- position + 1

    ObjectReader(
        path,
        names,
        Span<Member>.op_Implicit(members),
        repeated,
        structuralError,
        structuralPosition,
        firstUnknown,
        unknownPosition,
        unknownCount,
        e
    )

let private finish failure value =
    match failure with
    | ValueSome error -> Error error
    | ValueNone -> Ok value

let private versionValue = J.int |> J.refineWith "has the wrong value" ((=) version)

let private requestType =
    J.string |> J.refineWith "has the wrong value" ((=) "request")

let private messageText = J.utf8String (int ClientLimits.maxMessageUtf8Bytes)
let private answerText = boundedNonblank (int ClientLimits.maxMessageUtf8Bytes)
let private btwQuestion = boundedNonblank ClientLimits.maxQuestionUtf8Bytes
let private pageSize = sizedPage 1024
let private attachments = J.list J.string

let private emptyObject =
    let fields = [||]

    let write (w: Utf8JsonWriter) () =
        w.WriteStartObject()
        w.WriteEndObject()

    let read path element =
        let row = scan path fields Span<Member>.Empty 0 element
        finish (row.Shape -1) ()

    J.codec write read

let private oneField field codec =
    let fields = [| field |]

    let write (w: Utf8JsonWriter) value =
        w.WriteStartObject()
        writeField w field codec value
        w.WriteEndObject()

    let read path element =
        let mutable members = Unchecked.defaultof<Member>
        let row = scan path fields (MemoryMarshal.CreateSpan(&members, 1)) 0 element
        let mutable failure = row.Shape -1
        let value = row.Read(0, codec, &failure)
        row.Require(0, &failure)
        finish failure value

    J.codec write read

let private getTarget = oneField targetName identity
let private continueWorkdir = oneField workdirName AbsolutePath.codec
let private removedSession = oneField sessionIdName identity
let private deletedGroup = oneField groupIdName identity

let private answerArgs =
    let fields = [| sessionName; questionName; textName |]

    let write (w: Utf8JsonWriter) struct (session, question, text) =
        w.WriteStartObject()
        writeField w sessionName identity session
        writeField w questionName identity question
        writeField w textName answerText text
        w.WriteEndObject()

    let read path element =
        let mutable members = Members()
        let row = scan path fields (memberSpan &members fields.Length) 0 element
        let mutable failure = row.Shape -1
        let text = row.Read(2, answerText, &failure)
        let question = row.Read(1, identity, &failure)
        let session = row.Read(0, identity, &failure)
        row.Require(0, &failure)
        row.Require(1, &failure)
        row.Require(2, &failure)
        finish failure (struct (session, question, text))

    J.codec write read

let private messageArgs =
    let fields =
        [|
            textName
            attachmentsName
            contextOnlyName
            requireIdleName
            idleOverridesName
            targetName
            jsonSchemaName
        |]

    let write (w: Utf8JsonWriter) struct (text, paths, contextOnly, admission, target, schema) =
        w.WriteStartObject()
        writeField w textName messageText text
        writeField w attachmentsName attachments paths
        writeField w contextOnlyName J.bool contextOnly

        match admission with
        | MessageAdmission.Default -> ()
        | MessageAdmission.RequireIdle overrides ->
            writeField w requireIdleName J.bool true
            writeOptional w idleOverridesName idleOverrides overrides

        writeField w targetName messageTarget target
        writeOptional w jsonSchemaName J.string schema
        w.WriteEndObject()

    let read path element =
        let mutable members = Members()
        let row = scan path fields (memberSpan &members fields.Length) 0 element
        let mutable failure = row.Shape -1
        let schema = row.Optional(6, J.string, &failure)
        let target = row.Read(5, messageTarget, &failure)
        let overrides = row.Optional(4, idleOverrides, &failure)
        let idle = row.Optional(3, J.bool, &failure)
        let contextOnly = row.Read(2, J.bool, &failure)
        let paths = row.Read(1, attachments, &failure)
        let text = row.Read(0, messageText, &failure)
        row.Require(0, &failure)
        row.Require(1, &failure)
        row.Require(2, &failure)
        row.Require(5, &failure)

        match failure with
        | ValueSome error -> Error error
        | ValueNone when overrides.IsSome && idle <> Some true ->
            J.error path "idle_overrides requires require_idle to be true."
        | ValueNone ->
            let admission =
                if idle = Some true then
                    MessageAdmission.RequireIdle overrides
                else
                    MessageAdmission.Default

            Ok(struct (text, paths, contextOnly, admission, target, schema))

    J.codec write read

let private subscriptionArgs =
    let fields = [| sessionIdName; canonicalIdName |]

    let write (w: Utf8JsonWriter) struct (selector, canonical) =
        w.WriteStartObject()
        writeOptional w sessionIdName identity selector
        writeOptional w canonicalIdName identity canonical
        w.WriteEndObject()

    let read path element =
        let mutable members = Members()
        let row = scan path fields (memberSpan &members fields.Length) 0 element
        let mutable failure = row.Shape -1
        let canonical = row.Optional(1, identity, &failure)
        let selector = row.Optional(0, identity, &failure)

        match failure with
        | ValueSome error -> Error error
        | ValueNone when selector.IsSome && canonical.IsSome ->
            J.error path "cannot contain both session_id and canonical_id."
        | ValueNone -> Ok(struct (selector, canonical))

    J.codec write read

let private hostStatusArgs =
    let fields = [| cursorName; pageSizeName |]

    let write (w: Utf8JsonWriter) struct (cursor, size) =
        w.WriteStartObject()
        writeOptional w cursorName statusCursor cursor
        writeOptional w pageSizeName pageSize size
        w.WriteEndObject()

    let read path element =
        let mutable members = Members()
        let row = scan path fields (memberSpan &members fields.Length) 0 element
        let mutable failure = row.Shape -1
        let size = row.Optional(1, pageSize, &failure)
        let cursor = row.Optional(0, statusCursor, &failure)
        finish failure (struct (cursor, size))

    J.codec write read

let private deleteArgs =
    let fields = [| sessionIdName; forceName |]

    let write (w: Utf8JsonWriter) struct (session, force) =
        w.WriteStartObject()
        writeField w sessionIdName identity session
        writeField w forceName J.bool force
        w.WriteEndObject()

    let read path element =
        let mutable members = Members()
        let row = scan path fields (memberSpan &members fields.Length) 0 element
        let mutable failure = row.Shape -1
        let force = row.Read(1, J.bool, &failure)
        let session = row.Read(0, identity, &failure)
        row.Require(0, &failure)
        row.Require(1, &failure)
        finish failure (struct (session, force))

    J.codec write read

let private btwArgs =
    let fields = [| sessionIdName; questionName |]

    let write (w: Utf8JsonWriter) struct (session, question) =
        w.WriteStartObject()
        writeField w sessionIdName identity session
        writeField w questionName btwQuestion question
        w.WriteEndObject()

    let read path element =
        let mutable members = Members()
        let row = scan path fields (memberSpan &members fields.Length) 0 element
        let mutable failure = row.Shape -1
        let question = row.Read(1, btwQuestion, &failure)
        let session = row.Read(0, identity, &failure)
        row.Require(0, &failure)
        row.Require(1, &failure)
        finish failure (struct (session, question))

    J.codec write read

let private beginFrame (w: Utf8JsonWriter) family =
    w.WriteStartObject()

    if isNull w.Options.Encoder then
        w.WriteNumber(versionName.encoded, version)
    else
        w.WriteNumber(versionName.raw, version)

    writeTag w typeName family

let private beginCorrelated w family id =
    beginFrame w family
    writeField w idName identity id

let private writeRequestFrame (w: Utf8JsonWriter) id op codec args =
    beginCorrelated w "request" id
    writeTag w opName op
    writeField w argsName codec args
    w.WriteEndObject()

let private writeRequest w =
    function
    | Request.Answer(id, session, question, text) ->
        writeRequestFrame w id "session.answer" answerArgs (struct (session, question, text))
    | Request.QuitAgent id -> writeRequestFrame w id "host.quit" emptyObject ()
    | Request.Message m ->
        writeRequestFrame
            w
            m.id
            "session.message"
            messageArgs
            (struct (m.text, m.attachments, m.context_only, m.admission, m.target, m.json_schema))
    | Request.GetSession(id, target) -> writeRequestFrame w id "session.get" getTarget target
    | Request.ContinueSession(id, workdir) -> writeRequestFrame w id "session.continue" continueWorkdir workdir
    | Request.Sessions(id, query) -> writeRequestFrame w id "session.list" sessionsQuery query
    | Request.Control(id, request) -> writeRequestFrame w id "session.control" controlRequest request
    | Request.Settings(id, request) -> writeRequestFrame w id "settings" settingsRequest request
    | Request.ReadHistory(id, request) -> writeRequestFrame w id "session.history" historyRead request
    | Request.Rename(id, request) -> writeRequestFrame w id "session.rename" renameRequest request
    | Request.Profile(id, request) -> writeRequestFrame w id "profile" profileRequest request
    | Request.Worktree(id, request) -> writeRequestFrame w id "worktree" worktreeRequest request
    | Request.GroupPreset(id, request) -> writeRequestFrame w id "group.preset" groupPresetRequest request
    | Request.Group(id, request) -> writeRequestFrame w id "group" groupRequest request
    | Request.Subscribe(id, selector) ->
        writeRequestFrame w id "session.subscribe" subscriptionArgs (struct (selector, None))
    | Request.SubscribeSession(id, session) ->
        writeRequestFrame w id "session.subscribe" subscriptionArgs (struct (None, Some session))
    | Request.HostStatus(id, cursor, size) ->
        writeRequestFrame w id "host.status" hostStatusArgs (struct (cursor, size))
    | Request.DeleteSession(id, session, force) ->
        writeRequestFrame w id "session.delete" deleteArgs (struct (session, force))
    | Request.Btw(id, session, question) -> writeRequestFrame w id "session.btw" btwArgs (struct (session, question))

let private requestFields = [| versionName; typeName; idName; opName; argsName |]
let private uniqueStringError = "is required and must be a unique string"

let private readRequestFrame (row: ObjectReader) codec (failure: byref<J.DecodeError voption>) =
    failure <- row.Shape -1
    let args = row.Read(4, codec, &failure)
    let id = row.Read(2, identity, &failure)
    row.Read(1, requestType, &failure) |> ignore
    row.Read(0, versionValue, &failure) |> ignore
    row.Require(0, &failure)
    row.Require(1, &failure)
    row.Require(2, &failure)
    row.Require(4, &failure)
    struct (id, args)

let private readRequest path element =
    let mutable members = Members()

    let row =
        scan path requestFields (memberSpan &members requestFields.Length) (1 <<< 3) element

    let mutable failure = ValueNone

    match row.UniqueText 3 with
    | Some "session.get" ->
        let struct (id, target) = readRequestFrame row getTarget &failure
        finish failure (Request.GetSession(id, target))
    | Some "session.continue" ->
        let struct (id, workdir) = readRequestFrame row continueWorkdir &failure
        finish failure (Request.ContinueSession(id, workdir))
    | Some "session.answer" ->
        let struct (id, struct (session, question, text)) =
            readRequestFrame row answerArgs &failure

        finish failure (Request.Answer(id, session, question, text))
    | Some "host.quit" ->
        let struct (id, ()) = readRequestFrame row emptyObject &failure
        finish failure (Request.QuitAgent id)
    | Some "session.message" ->
        let struct (id, struct (text, paths, contextOnly, admission, target, schema)) =
            readRequestFrame row messageArgs &failure

        finish
            failure
            (Request.Message
                {
                    id = id
                    text = text
                    attachments = paths
                    context_only = contextOnly
                    admission = admission
                    target = target
                    json_schema = schema
                })
    | Some "session.list" ->
        let struct (id, query) = readRequestFrame row sessionsQuery &failure
        finish failure (Request.Sessions(id, query))
    | Some "session.control" ->
        let struct (id, request) = readRequestFrame row controlRequest &failure
        finish failure (Request.Control(id, request))
    | Some "settings" ->
        let struct (id, request) = readRequestFrame row settingsRequest &failure
        finish failure (Request.Settings(id, request))
    | Some "session.history" ->
        let struct (id, request) = readRequestFrame row historyRead &failure
        finish failure (Request.ReadHistory(id, request))
    | Some "session.rename" ->
        let struct (id, request) = readRequestFrame row renameRequest &failure
        finish failure (Request.Rename(id, request))
    | Some "profile" ->
        let struct (id, request) = readRequestFrame row profileRequest &failure
        finish failure (Request.Profile(id, request))
    | Some "worktree" ->
        let struct (id, request) = readRequestFrame row worktreeRequest &failure
        finish failure (Request.Worktree(id, request))
    | Some "group.preset" ->
        let struct (id, request) = readRequestFrame row groupPresetRequest &failure
        finish failure (Request.GroupPreset(id, request))
    | Some "group" ->
        let struct (id, request) = readRequestFrame row groupRequest &failure
        finish failure (Request.Group(id, request))
    | Some "session.subscribe" ->
        let struct (id, struct (selector, canonical)) =
            readRequestFrame row subscriptionArgs &failure

        match canonical with
        | Some session -> finish failure (Request.SubscribeSession(id, session))
        | None -> finish failure (Request.Subscribe(id, selector))
    | Some "host.status" ->
        let struct (id, struct (cursor, size)) =
            readRequestFrame row hostStatusArgs &failure

        finish failure (Request.HostStatus(id, cursor, size))
    | Some "session.delete" ->
        let struct (id, struct (session, force)) = readRequestFrame row deleteArgs &failure
        finish failure (Request.DeleteSession(id, session, force))
    | Some "session.btw" ->
        let struct (id, struct (session, question)) = readRequestFrame row btwArgs &failure
        finish failure (Request.Btw(id, session, question))
    | Some _ -> J.fieldError path opName.raw "is not a known case"
    | None -> J.fieldError path opName.raw uniqueStringError

let request: J.Codec<Request> = J.codec writeRequest readRequest

let private deltaData =
    let fields = [| sessionName; afterName; reasoningName; textName |]

    let write (w: Utf8JsonWriter) struct (session, after, reasoning, text) =
        w.WriteStartObject()
        writeField w sessionName identity session
        writeOptional w afterName J.string after
        writeField w reasoningName J.bool reasoning
        writeField w textName J.string text
        w.WriteEndObject()

    let read path element =
        let mutable members = Members()
        let row = scan path fields (memberSpan &members fields.Length) 0 element
        let mutable failure = row.Shape -1
        let text = row.Read(3, J.string, &failure)
        let reasoning = row.Read(2, J.bool, &failure)
        let after = row.Optional(1, J.string, &failure)
        let session = row.Read(0, identity, &failure)
        row.Require(0, &failure)
        row.Require(2, &failure)
        row.Require(3, &failure)
        finish failure (struct (session, after, reasoning, text))

    J.codec write read

let private turnFinishedData =
    let fields = [| sessionName; inputName |]

    let write (w: Utf8JsonWriter) struct (session, input) =
        w.WriteStartObject()
        writeField w sessionName identity session
        writeField w inputName identity input
        w.WriteEndObject()

    let read path element =
        let mutable members = Members()
        let row = scan path fields (memberSpan &members fields.Length) 0 element
        let mutable failure = row.Shape -1
        let input = row.Read(1, identity, &failure)
        let session = row.Read(0, identity, &failure)
        row.Require(0, &failure)
        row.Require(1, &failure)
        finish failure (struct (session, input))

    J.codec write read

let private startupNoticeData =
    let fields = [| instanceName; indexName; textName |]

    let write (w: Utf8JsonWriter) struct (instance, index, text) =
        w.WriteStartObject()
        writeField w instanceName J.string instance
        writeField w indexName J.int index
        writeField w textName J.string text
        w.WriteEndObject()

    let read path element =
        let mutable members = Members()
        let row = scan path fields (memberSpan &members fields.Length) 0 element
        let mutable failure = row.Shape -1
        let text = row.Read(2, J.string, &failure)
        let index = row.Read(1, J.int, &failure)
        let instance = row.Read(0, J.string, &failure)
        row.Require(0, &failure)
        row.Require(1, &failure)
        row.Require(2, &failure)
        finish failure (struct (instance, index, text))

    J.codec write read

let private errorData =
    let fields = [| codeName; textName |]

    let write (w: Utf8JsonWriter) struct (code, text) =
        w.WriteStartObject()
        writeField w codeName problemCode code
        writeField w textName J.string text
        w.WriteEndObject()

    let read path element =
        let mutable members = Members()
        let row = scan path fields (memberSpan &members fields.Length) 0 element
        let mutable failure = row.Shape -1
        let text = row.Read(1, J.string, &failure)
        let code = row.Read(0, problemCode, &failure)
        row.Require(0, &failure)
        row.Require(1, &failure)
        finish failure (struct (code, text))

    J.codec write read

let private sessionErrorData =
    let fields = [| sessionName; codeName; textName |]

    let write (w: Utf8JsonWriter) struct (session, code, text) =
        w.WriteStartObject()
        writeField w sessionName identity session
        writeField w codeName problemCode code
        writeField w textName J.string text
        w.WriteEndObject()

    let read path element =
        let mutable members = Members()
        let row = scan path fields (memberSpan &members fields.Length) 0 element
        let mutable failure = row.Shape -1
        let text = row.Read(2, J.string, &failure)
        let code = row.Read(1, problemCode, &failure)
        let session = row.Read(0, identity, &failure)
        row.Require(0, &failure)
        row.Require(1, &failure)
        row.Require(2, &failure)
        finish failure (struct (session, code, text))

    J.codec write read

let private writeEventFrame (w: Utf8JsonWriter) tag codec data =
    beginFrame w "event"
    writeTag w eventName tag
    writeField w dataName codec data
    w.WriteEndObject()

let private writeEvent w =
    function
    | HostEvent.SummaryUpdated entry -> writeEventFrame w "session.updated" sessionListEntry entry
    | HostEvent.SessionRemoved id -> writeEventFrame w "session.removed" removedSession id
    | HostEvent.Host host -> writeEventFrame w "host.hello" hostSnapshot host
    | HostEvent.Session snapshot -> writeEventFrame w "session.detail" sessionDetail snapshot
    | HostEvent.Message message -> writeEventFrame w "session.message" messageSnapshot message
    | HostEvent.Task task -> writeEventFrame w "session.task" taskSnapshot task
    | HostEvent.Delta(session, after, reasoning, text) ->
        writeEventFrame w "session.delta" deltaData (struct (session, after, reasoning, text))
    | HostEvent.TurnFinished(session, input) ->
        writeEventFrame w "turn_finished" turnFinishedData (struct (session, input))
    | HostEvent.StartupNotice(instance, index, text) ->
        writeEventFrame w "host.notice" startupNoticeData (struct (instance, index, text))
    | HostEvent.Stopping -> writeEventFrame w "host.stopping" emptyObject ()
    | HostEvent.ToolCatalogChanged -> writeEventFrame w "tools.changed" emptyObject ()
    | HostEvent.GroupUpdated snapshot -> writeEventFrame w "group.updated" groupSnapshot snapshot
    | HostEvent.GroupDeleted groupId -> writeEventFrame w "group.deleted" deletedGroup groupId
    | HostEvent.GroupMessage message -> writeEventFrame w "group.message" groupMessage message

let private writeAdmission w tag codec session input sequence =
    writeField w sessionName identity session
    writeField w inputName codec input
    writeField w sequenceName J.int64 sequence
    writeTag w opName tag

let private writeReplyField w tag field codec value =
    writeField w field codec value
    writeTag w opName tag

let private writeReply (w: Utf8JsonWriter) id payload =
    beginCorrelated w "reply" id
    writeName w resultName
    w.WriteStartObject()

    match payload with
    | HostReply.History(session, items) ->
        writeField w sessionName identity session
        writeReplyField w "session.history" itemsName historyReply items
    | HostReply.Settings items -> writeReplyField w "settings" itemsName settingsSnapshot items
    | HostReply.AvailableModels items ->
        writeReplyField w "settings.available_models" itemsName availableModelsReply items
    | HostReply.Accepted(kind, session, input, sequence) ->
        match kind with
        | AdmissionKind.Message -> writeAdmission w "session.message" recordIdentity session input sequence
        | AdmissionKind.Control -> writeAdmission w "session.control" J.string session input sequence
        | AdmissionKind.Answer -> writeAdmission w "session.answer" J.string session input sequence
    | HostReply.Quitting -> writeTag w opName "host.quit"
    | HostReply.SessionDetail detail ->
        writeTag w opName "session.get"
        writeField w detailName sessionDetail detail
    | HostReply.Sessions items -> writeReplyField w "session.list" itemsName sessionPage items
    | HostReply.Capabilities items -> writeReplyField w "settings.capabilities" itemsName capabilityPage items
    | HostReply.Renamed session -> writeReplyField w "session.rename" sessionName identity session
    | HostReply.Profile items -> writeReplyField w "profile" itemsName profileReply items
    | HostReply.Worktree worktree -> writeReplyField w "worktree" worktreeName worktreeReply worktree
    | HostReply.GroupPreset items -> writeReplyField w "group.preset" itemsName groupPresetReply items
    | HostReply.Group items -> writeReplyField w "group" itemsName groupReply items
    | HostReply.Subscribed sessionId ->
        writeOptional w sessionIdName identity sessionId
        writeTag w opName "session.subscribe"
    | HostReply.Btw(session, answer) ->
        writeField w sessionName identity session
        writeReplyField w "session.btw" answerName J.string answer
    | HostReply.HostStatus status -> writeReplyField w "host.status" statusName hostStatusSnapshot status
    | HostReply.Deleted(sessionId, deletedCount) ->
        writeField w sessionIdName identity sessionId
        writeReplyField w "session.delete" deletedCountName J.int deletedCount

    w.WriteEndObject()
    w.WriteEndObject()

let private writeServer (w: Utf8JsonWriter) =
    function
    | ServerFrame.Reply(id, payload) -> writeReply w id payload
    | ServerFrame.Event e -> writeEvent w e
    | ServerFrame.Problem p ->
        match p.owner with
        | ProblemOwner.Request id ->
            beginCorrelated w "reply" id
            writeField w errorName errorData (struct (p.code, p.text))
            w.WriteEndObject()
        | ProblemOwner.Session session ->
            writeEventFrame w "session.error" sessionErrorData (struct (session, p.code, p.text))
        | ProblemOwner.Host -> writeEventFrame w "host.error" errorData (struct (p.code, p.text))

let private serverFields =
    [| versionName; typeName; idName; eventName; dataName; resultName; errorName |]

let private versionSlot = 0
let private typeSlot = 1
let private idSlot = 2
let private eventSlot = 3
let private dataSlot = 4
let private resultSlot = 5
let private errorSlot = 6
let private bit index = 1 <<< index

let private discriminators =
    bit typeSlot ||| bit eventSlot ||| bit resultSlot ||| bit errorSlot

let private eventShape =
    bit versionSlot ||| bit typeSlot ||| bit eventSlot ||| bit dataSlot

let private replyShape payloadSlot =
    bit versionSlot ||| bit typeSlot ||| bit idSlot ||| bit payloadSlot

let private readVersion (row: ObjectReader) (failure: byref<J.DecodeError voption>) =
    row.Read(versionSlot, versionValue, &failure) |> ignore
    row.Require(versionSlot, &failure)

let private readEventFrame (row: ObjectReader) codec (failure: byref<J.DecodeError voption>) =
    failure <- row.Shape eventShape
    let data = row.Read(dataSlot, codec, &failure)
    readVersion row &failure
    row.Require(dataSlot, &failure)
    data

let private problem owner code text =
    ServerFrame.Problem
        {
            owner = owner
            code = code
            text = text
        }

let private readEvent path (row: ObjectReader) =
    let mutable failure = ValueNone

    match row.UniqueText eventSlot with
    | Some "session.updated" ->
        let entry = readEventFrame row sessionListEntry &failure
        finish failure (ServerFrame.Event(HostEvent.SummaryUpdated entry))
    | Some "session.removed" ->
        let id = readEventFrame row removedSession &failure
        finish failure (ServerFrame.Event(HostEvent.SessionRemoved id))
    | Some "host.hello" ->
        let host = readEventFrame row hostSnapshot &failure
        finish failure (ServerFrame.Event(HostEvent.Host host))
    | Some "session.detail" ->
        let snapshot = readEventFrame row sessionDetail &failure
        finish failure (ServerFrame.Event(HostEvent.Session snapshot))
    | Some "session.message" ->
        let message = readEventFrame row messageSnapshot &failure
        finish failure (ServerFrame.Event(HostEvent.Message message))
    | Some "session.task" ->
        let task = readEventFrame row taskSnapshot &failure
        finish failure (ServerFrame.Event(HostEvent.Task task))
    | Some "session.delta" ->
        let struct (session, after, reasoning, text) = readEventFrame row deltaData &failure
        finish failure (ServerFrame.Event(HostEvent.Delta(session, after, reasoning, text)))
    | Some "turn_finished" ->
        let struct (session, input) = readEventFrame row turnFinishedData &failure
        finish failure (ServerFrame.Event(HostEvent.TurnFinished(session, input)))
    | Some "host.notice" ->
        let struct (instance, index, text) = readEventFrame row startupNoticeData &failure
        finish failure (ServerFrame.Event(HostEvent.StartupNotice(instance, index, text)))
    | Some "tools.changed" ->
        readEventFrame row emptyObject &failure
        finish failure (ServerFrame.Event HostEvent.ToolCatalogChanged)
    | Some "host.stopping" ->
        readEventFrame row emptyObject &failure
        finish failure (ServerFrame.Event HostEvent.Stopping)
    | Some "group.updated" ->
        let snapshot = readEventFrame row groupSnapshot &failure
        finish failure (ServerFrame.Event(HostEvent.GroupUpdated snapshot))
    | Some "group.deleted" ->
        let id = readEventFrame row deletedGroup &failure
        finish failure (ServerFrame.Event(HostEvent.GroupDeleted id))
    | Some "group.message" ->
        let message = readEventFrame row groupMessage &failure
        finish failure (ServerFrame.Event(HostEvent.GroupMessage message))
    | Some "host.error" ->
        let struct (code, text) = readEventFrame row errorData &failure
        finish failure (problem ProblemOwner.Host code text)
    | Some "session.error" ->
        let struct (session, code, text) = readEventFrame row sessionErrorData &failure
        finish failure (problem (ProblemOwner.Session session) code text)
    | Some _ -> J.fieldError path eventName.raw "is not a known case"
    | None -> J.fieldError path eventName.raw uniqueStringError

let private readCorrelated (row: ObjectReader) payloadSlot (failure: byref<J.DecodeError voption>) =
    let id = row.Read(idSlot, identity, &failure)
    readVersion row &failure
    row.Require(idSlot, &failure)
    row.Require(payloadSlot, &failure)
    id

let private readRejected (row: ObjectReader) =
    let mutable failure = row.Shape(replyShape errorSlot)
    let struct (code, text) = row.Read(errorSlot, errorData, &failure)
    let id = readCorrelated row errorSlot &failure
    finish failure (problem (ProblemOwner.Request id) code text)

let private resultFields =
    [|
        opName
        detailName
        sessionName
        itemsName
        inputName
        sequenceName
        worktreeName
        sessionIdName
        answerName
        statusName
        deletedCountName
    |]

let private resultOp = 0
let private resultDetail = 1
let private resultSession = 2
let private resultItems = 3
let private resultInput = 4
let private resultSequence = 5
let private resultWorktree = 6
let private resultSessionId = 7
let private resultAnswer = 8
let private resultStatus = 9
let private resultDeletedCount = 10

let private checkResultShape
    (envelope: ObjectReader)
    (row: ObjectReader)
    shape
    (envelopeFailure: byref<J.DecodeError voption>)
    (failure: byref<J.DecodeError voption>)
    =
    envelopeFailure <- envelope.Shape(replyShape resultSlot)

    failure <-
        match envelopeFailure with
        | ValueSome _ -> envelopeFailure
        | ValueNone -> row.Shape(bit resultOp ||| shape)

let private readResultField
    (envelope: ObjectReader)
    (row: ObjectReader)
    index
    codec
    (envelopeFailure: byref<J.DecodeError voption>)
    (failure: byref<J.DecodeError voption>)
    =
    checkResultShape envelope row (bit index) &envelopeFailure &failure
    let value = row.Read(index, codec, &failure)
    row.Require(index, &failure)
    value

let private readResultPair
    (envelope: ObjectReader)
    (row: ObjectReader)
    first
    firstCodec
    second
    secondCodec
    (envelopeFailure: byref<J.DecodeError voption>)
    (failure: byref<J.DecodeError voption>)
    =
    checkResultShape envelope row (bit first ||| bit second) &envelopeFailure &failure
    let right = row.Read(second, secondCodec, &failure)
    let left = row.Read(first, firstCodec, &failure)
    row.Require(first, &failure)
    row.Require(second, &failure)
    struct (left, right)

let private readAdmission
    (envelope: ObjectReader)
    (row: ObjectReader)
    kind
    inputCodec
    (envelopeFailure: byref<J.DecodeError voption>)
    (failure: byref<J.DecodeError voption>)
    =
    checkResultShape
        envelope
        row
        (bit resultSession ||| bit resultInput ||| bit resultSequence)
        &envelopeFailure
        &failure

    let sequence = row.Read(resultSequence, J.int64, &failure)
    let input = row.Read(resultInput, inputCodec, &failure)
    let session = row.Read(resultSession, identity, &failure)
    row.Require(resultSession, &failure)
    row.Require(resultInput, &failure)
    row.Require(resultSequence, &failure)
    HostReply.Accepted(kind, session, input, sequence)

let private readReplyBody
    (envelope: ObjectReader)
    (row: ObjectReader)
    op
    (envelopeFailure: byref<J.DecodeError voption>)
    (failure: byref<J.DecodeError voption>)
    =
    match op with
    | "session.get" ->
        ValueSome(
            HostReply.SessionDetail(readResultField envelope row resultDetail sessionDetail &envelopeFailure &failure)
        )
    | "session.history" ->
        let struct (session, items) =
            readResultPair envelope row resultSession identity resultItems historyReply &envelopeFailure &failure

        ValueSome(HostReply.History(session, items))
    | "settings" ->
        ValueSome(
            HostReply.Settings(readResultField envelope row resultItems settingsSnapshot &envelopeFailure &failure)
        )
    | "settings.available_models" ->
        ValueSome(
            HostReply.AvailableModels(
                readResultField envelope row resultItems availableModelsReply &envelopeFailure &failure
            )
        )
    | "session.message" ->
        ValueSome(readAdmission envelope row AdmissionKind.Message recordIdentity &envelopeFailure &failure)
    | "session.control" ->
        ValueSome(readAdmission envelope row AdmissionKind.Control J.string &envelopeFailure &failure)
    | "session.answer" -> ValueSome(readAdmission envelope row AdmissionKind.Answer J.string &envelopeFailure &failure)
    | "host.quit" ->
        checkResultShape envelope row 0 &envelopeFailure &failure
        ValueSome HostReply.Quitting
    | "session.list" ->
        ValueSome(HostReply.Sessions(readResultField envelope row resultItems sessionPage &envelopeFailure &failure))
    | "settings.capabilities" ->
        ValueSome(
            HostReply.Capabilities(readResultField envelope row resultItems capabilityPage &envelopeFailure &failure)
        )
    | "session.rename" ->
        ValueSome(HostReply.Renamed(readResultField envelope row resultSession identity &envelopeFailure &failure))
    | "profile" ->
        ValueSome(HostReply.Profile(readResultField envelope row resultItems profileReply &envelopeFailure &failure))
    | "worktree" ->
        ValueSome(
            HostReply.Worktree(readResultField envelope row resultWorktree worktreeReply &envelopeFailure &failure)
        )
    | "group.preset" ->
        ValueSome(
            HostReply.GroupPreset(readResultField envelope row resultItems groupPresetReply &envelopeFailure &failure)
        )
    | "group" ->
        ValueSome(HostReply.Group(readResultField envelope row resultItems groupReply &envelopeFailure &failure))
    | "session.subscribe" ->
        checkResultShape envelope row (bit resultSessionId) &envelopeFailure &failure
        ValueSome(HostReply.Subscribed(row.Optional(resultSessionId, identity, &failure)))
    | "session.btw" ->
        let struct (session, answer) =
            readResultPair envelope row resultSession identity resultAnswer J.string &envelopeFailure &failure

        ValueSome(HostReply.Btw(session, answer))
    | "host.status" ->
        ValueSome(
            HostReply.HostStatus(readResultField envelope row resultStatus hostStatusSnapshot &envelopeFailure &failure)
        )
    | "session.delete" ->
        let struct (sessionId, count) =
            readResultPair envelope row resultSessionId identity resultDeletedCount J.int &envelopeFailure &failure

        ValueSome(HostReply.Deleted(sessionId, count))
    | _ -> ValueNone

let private resultOpError path message =
    Error(J.atProperty path resultName.raw (J.atProperty "" opName.raw { path = ""; message = message }))

let private readReply path (row: ObjectReader) =
    match row.Unique resultSlot with
    | ValueNone -> resultOpError path uniqueStringError
    | ValueSome result ->
        let mutable members = Members()

        let resultRow =
            scan "" resultFields (memberSpan &members resultFields.Length) (bit resultOp) result

        match resultRow.UniqueText resultOp with
        | None -> resultOpError path uniqueStringError
        | Some op ->
            let mutable envelopeFailure = ValueNone
            let mutable failure = ValueNone

            match readReplyBody row resultRow op &envelopeFailure &failure with
            | ValueNone -> resultOpError path "is not a known case"
            | ValueSome body ->
                match envelopeFailure, failure with
                | ValueSome error, _ -> Error error
                | ValueNone, ValueSome error -> Error(J.atProperty path resultName.raw error)
                | ValueNone, ValueNone ->
                    let id = readCorrelated row resultSlot &failure
                    finish failure (ServerFrame.Reply(id, body))

let private readServer path element =
    let mutable members = Members()

    let row =
        scan path serverFields (memberSpan &members serverFields.Length) discriminators element

    match row.UniqueText typeSlot with
    | Some "reply" ->
        match row.Unique errorSlot with
        | ValueSome _ -> readRejected row
        | ValueNone -> readReply path row
    | Some "event" -> readEvent path row
    | _ -> J.fieldError path typeName.raw uniqueStringError

let server: J.Codec<ServerFrame> = J.codec writeServer readServer
