namespace Galatea.Protocol

open System
open System.Text.Json
open System.Text.Json.Nodes

/// Stable filters for an authorized, paged Session listing.
type SessionsQuery =
    { session_id: string option
      query: string option
      directory: string option
      state: string option
      include_ended: bool
      attention_only: bool
      cursor: string option
      page_size: int option }

module SessionsQuery =
    let empty =
        { session_id = None
          query = None
          directory = None
          state = None
          include_ended = false
          attention_only = false
          cursor = None
          page_size = None }

    let ofJson (root: JsonElement) =
        if root.ValueKind <> JsonValueKind.Object then
            invalidOp "A sessions query must be an object."

        let allowed =
            set
                [ "kind"
                  "id"
                  "query"
                  "session_id"
                  "directory"
                  "state"
                  "include_ended"
                  "attention_only"
                  "cursor"
                  "page_size" ]

        if
            root.EnumerateObject()
            |> Seq.exists (fun field -> not (allowed.Contains field.Name))
        then
            invalidOp "Unknown sessions field."

        let text name =
            match root.TryGetProperty(name: string) with
            | false, _ -> None
            | true, value when value.ValueKind = JsonValueKind.Null -> None
            | true, value when value.ValueKind = JsonValueKind.String -> value.GetString() |> Option.ofObj
            | _ -> invalidOp (name + " must be text.")

        let flag name =
            match root.TryGetProperty(name: string) with
            | false, _ -> false
            | true, value when value.ValueKind = JsonValueKind.True -> true
            | true, value when value.ValueKind = JsonValueKind.False -> false
            | _ -> invalidOp (name + " must be a boolean.")

        let pageSize =
            match root.TryGetProperty "page_size" with
            | false, _ -> None
            | true, value ->
                let mutable count = 0

                if value.ValueKind <> JsonValueKind.Number || not (value.TryGetInt32(&count)) then
                    invalidOp "page_size must be an integer."

                if count < 1 || count > 100 then
                    invalidOp "page_size must be between 1 and 100."

                Some count

        { session_id = text "session_id"
          query = text "query"
          directory = text "directory"
          state = text "state"
          include_ended = flag "include_ended"
          attention_only = flag "attention_only"
          cursor = text "cursor"
          page_size = pageSize }

    let toJson id (query: SessionsQuery) =
        let root = JsonObject()
        root.Add("kind", JsonValue.Create "sessions")
        root.Add("id", JsonValue.Create(id: string))

        let optional name value =
            value
            |> Option.iter (fun (text: string) -> root.Add(name, JsonValue.Create text))

        optional "session_id" query.session_id
        optional "query" query.query
        optional "directory" query.directory
        optional "state" query.state
        optional "cursor" query.cursor

        if query.include_ended then
            root.Add("include_ended", JsonValue.Create true)

        if query.attention_only then
            root.Add("attention_only", JsonValue.Create true)

        query.page_size
        |> Option.iter (fun count -> root.Add("page_size", JsonValue.Create count))

        JsonSerializer.SerializeToElement root

type HistoryPart =
    { kind: string
      text: string option
      digest: string option
      media_type: string option
      byte_length: int64 option
      preview: string option }

/// A neutral retained conversation item; metadata remains an operation-specific payload.
type HistoryItem =
    { id: string
      record: string
      session: string
      sequence: int64
      recorded_at_ms: int64
      kind: string
      label: string
      text: string option
      state: string option
      call: string option
      turn: string option
      attempt: string option
      source: string option
      principal: string option
      channel: string option
      parts: HistoryPart list
      part_count: int
      arguments: string option
      metadata: JsonElement option
      availability: string }

module HistoryItem =
    let ofJson (value: JsonElement) =
        if value.ValueKind <> JsonValueKind.Object then
            raise (JsonException "A history item must be an object.")

        let decoded =
            value.Deserialize<HistoryItem>()
            |> Option.ofObj
            |> Option.defaultWith (fun () -> raise (JsonException "A history item is required."))

        let text (value: string | null) =
            match value with
            | null -> ""
            | value -> value

        let parts = if isNull (box decoded.parts) then [] else decoded.parts

        let partCount =
            match value.TryGetProperty "part_count" with
            | true, _ -> decoded.part_count
            | false, _ -> parts.Length

        { decoded with
            id = text decoded.id
            record = text decoded.record
            session = text decoded.session
            kind = text decoded.kind
            label = text decoded.label
            availability = text decoded.availability
            parts = parts
            part_count = partCount }

/// A complete goal definition submitted by a client.
type GoalDefinitionRequest =
    { objective: string
      requirements: string list
      deadline: string option }

type GoalRequest =
    { session: string
      expected_revision: int64
      definition: GoalDefinitionRequest option }

module GoalRequest =
    let ofJson (root: JsonElement) =
        let allowed =
            set
                [ "kind"
                  "id"
                  "control"
                  "session"
                  "expected_revision"
                  "objective"
                  "requirements"
                  "deadline"
                  "clear" ]

        if
            root.EnumerateObject()
            |> Seq.exists (fun field -> not (allowed.Contains field.Name))
        then
            invalidOp "Unknown goal field."

        let text name =
            let value = root.GetProperty(name: string)

            if value.ValueKind <> JsonValueKind.String then
                invalidOp (name + " must be text.")

            value.GetString()
            |> Option.ofObj
            |> Option.defaultWith (fun () -> invalidOp "Expected text.")

        let revision = root.GetProperty("expected_revision")
        let mutable expected = 0L

        if
            revision.ValueKind <> JsonValueKind.Number
            || not (revision.TryGetInt64(&expected))
            || expected < 0L
        then
            invalidOp "expected_revision must be a nonnegative integer."

        let definition =
            match root.TryGetProperty "clear" with
            | true, clear ->
                if
                    clear.ValueKind <> JsonValueKind.True
                    || [ "objective"; "requirements"; "deadline" ]
                       |> List.exists (fun field -> fst (root.TryGetProperty field))
                then
                    invalidOp "Clearing a goal requires clear:true and no definition fields."

                None
            | _ ->
                let requirements =
                    match root.TryGetProperty "requirements" with
                    | false, _ -> []
                    | true, values when values.ValueKind = JsonValueKind.Array ->
                        values.EnumerateArray()
                        |> Seq.map (fun value ->
                            if value.ValueKind <> JsonValueKind.String then
                                invalidOp "A requirement must be text."

                            let name =
                                value.GetString()
                                |> Option.ofObj
                                |> Option.defaultWith (fun () -> invalidOp "Expected text.")

                            if
                                String.IsNullOrWhiteSpace name
                                || System.Text.Encoding.UTF8.GetByteCount name > 256
                            then
                                invalidOp "A requirement must be nonempty and at most 256 UTF-8 bytes."

                            name)
                        |> Seq.toList
                    | _ -> invalidOp "requirements must be an array."

                Some
                    { objective = text "objective"
                      requirements = requirements
                      deadline =
                        if fst (root.TryGetProperty "deadline") then
                            Some(text "deadline")
                        else
                            None }

        { session = text "session"
          expected_revision = expected
          definition = definition }

    let toJson id (request: GoalRequest) =
        let root = JsonObject()
        root["kind"] <- JsonValue.Create "control"
        root["control"] <- JsonValue.Create "goal"
        root["id"] <- JsonValue.Create(id: string)
        root["session"] <- JsonValue.Create request.session
        root["expected_revision"] <- JsonValue.Create request.expected_revision

        match request.definition with
        | None -> root["clear"] <- JsonValue.Create true
        | Some definition ->
            root["objective"] <- JsonValue.Create definition.objective
            root["requirements"] <- JsonSerializer.SerializeToNode definition.requirements

            definition.deadline
            |> Option.iter (fun value -> root["deadline"] <- JsonValue.Create value)

        JsonSerializer.SerializeToElement root
