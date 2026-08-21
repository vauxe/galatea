namespace Galatea.Runtime

open System
open System.Globalization
open System.Security.Cryptography
open System.Text
open Galatea.Core
open Microsoft.Data.Sqlite
open Microsoft.FSharp.Reflection

[<RequireQualifiedAccess>]
type EventState =
    | Ready
    | Running
    | Settled

[<RequireQualifiedAccess>]
type OperationKind =
    | Model
    | ReplaceProfile
    | CreateGoal
    | ReviseGoal
    | ChangeGoalStatus
    | CreateMemory
    | ReviseMemory
    | SetMemoryPin
    | RetireMemory
    | Reply
    | CallTool
    | ScheduleReminder
    | CancelReminder
    | Continue

module OperationKind =
    let ofEffect =
        function
        | Effect.ReplaceProfile _ -> OperationKind.ReplaceProfile
        | Effect.CreateGoal _ -> OperationKind.CreateGoal
        | Effect.ReviseGoal _ -> OperationKind.ReviseGoal
        | Effect.ChangeGoalStatus _ -> OperationKind.ChangeGoalStatus
        | Effect.CreateMemory _ -> OperationKind.CreateMemory
        | Effect.ReviseMemory _ -> OperationKind.ReviseMemory
        | Effect.SetMemoryPin _ -> OperationKind.SetMemoryPin
        | Effect.RetireMemory _ -> OperationKind.RetireMemory
        | Effect.Reply _ -> OperationKind.Reply
        | Effect.CallTool _ -> OperationKind.CallTool
        | Effect.ScheduleReminder _ -> OperationKind.ScheduleReminder
        | Effect.CancelReminder _ -> OperationKind.CancelReminder
        | Effect.Continue _ -> OperationKind.Continue

[<RequireQualifiedAccess>]
type OperationState =
    | Ready
    | Running
    | Waiting
    | Settled
    | Uncertain

[<RequireQualifiedAccess>]
type AttemptPolicy =
    | Repeatable
    | AtMostOnce

[<RequireQualifiedAccess>]
type AttemptState =
    | Running
    | Returned
    | Failed
    | Unknown

[<RequireQualifiedAccess>]
type ObservationOutcome =
    | Returned
    | Refused
    | Failed
    | Unknown
    | Notification

[<RequireQualifiedAccess>]
type ScheduledWorkKind =
    | Event
    | Operation
    | Reminder

type StateRow =
    { id: string
      revision: int64
      nextPosition: int64
      nextPublicationPosition: int64
      lastScheduledKind: ScheduledWorkKind option
      eventSchedulePosition: int64
      eventScheduleCeiling: int64
      operationSchedulePosition: int64
      operationScheduleCeiling: int64
      reminderSchedulePosition: int64
      reminderScheduleCeiling: int64
      payload: byte[]
      updatedAt: int64 }

type ThreadRow =
    { id: string
      revision: int64
      payload: byte[] }

type EventRow =
    { id: string
      position: int64
      historyPosition: int64 option
      threadId: string
      kind: EventKind
      source: byte[]
      payloadDigest: string
      payload: byte[]
      detailAvailable: bool
      state: EventState
      createdAt: int64 }

module internal PayloadDigest =

    let compute (payload: byte[]) =
        if isNull payload then
            nullArg "payload"

        SHA256.HashData payload |> Convert.ToHexString |> _.ToLowerInvariant()

type OperationRow =
    { id: string
      position: int64
      threadId: string
      eventId: string
      subjectId: string option
      parentId: string option
      parentPosition: int64 option
      kind: OperationKind
      payload: byte[]
      detailAvailable: bool
      state: OperationState
      dueAt: int64 option
      createdAt: int64
      updatedAt: int64 }

type AttemptRow =
    { operationId: string
      number: int64
      adapter: string
      policy: AttemptPolicy
      state: AttemptState
      startedAt: int64
      completedAt: int64 option }

type ObservationRow =
    { id: string
      position: int64
      operationId: string
      attemptNumber: int64 option
      outcome: ObservationOutcome
      payload: byte[]
      detailAvailable: bool
      createsEvent: bool
      recordedAt: int64 }

type ContentObjectRow =
    { position: int64
      digest: string
      mediaType: string
      byteLength: int64
      createdAt: int64 }

type internal RowColumn =
    { name: string
      valueType: Type
      nullable: bool
      sqlType: string
      allowedSqlValues: string list option }

module private RowShape =

    let private optionDefinition = typedefof<option<_>>

    let isOption (value: Type) =
        value.IsGenericType && value.GetGenericTypeDefinition() = optionDefinition

    let valueType value =
        if isOption value then
            value.GetGenericArguments()[0]
        else
            value

    let private snakeCase (value: string) =
        let result = StringBuilder(value.Length + 4)

        for index = 0 to value.Length - 1 do
            let character = value[index]

            if Char.IsUpper character then
                if index > 0 then
                    result.Append '_' |> ignore

                result.Append(Char.ToLower(character, CultureInfo.InvariantCulture)) |> ignore
            else
                result.Append character |> ignore

        result.ToString()

    let private unionCases value =
        if FSharpType.IsUnion value then
            let cases = FSharpType.GetUnionCases value

            if cases |> Array.forall (fun case -> case.GetFields().Length = 0) then
                Some cases
            else
                None
        else
            None

    let private sqlType =
        function
        | value when value = typeof<int64> -> "INTEGER"
        | value when value = typeof<string> -> "TEXT"
        | value when value = typeof<byte[]> -> "BLOB"
        | value when value = typeof<bool> -> "INTEGER"
        | value when Option.isSome (unionCases value) -> "TEXT"
        | value -> invalidArg "row" (sprintf "unsupported storage field type %s" value.FullName)

    let unionName value =
        let case, _ = FSharpValue.GetUnionFields(value, value.GetType())
        snakeCase case.Name

    let columns (rowType: Type) =
        if not (FSharpType.IsRecord rowType) then
            invalidArg "row" (sprintf "%s is not an F# record" rowType.FullName)

        FSharpType.GetRecordFields rowType
        |> Array.map (fun field ->
            let valueType = valueType field.PropertyType

            let allowedSqlValues =
                match unionCases valueType with
                | Some cases ->
                    cases
                    |> Array.map (fun case -> "'" + (snakeCase case.Name).Replace("'", "''") + "'")
                    |> Array.toList
                    |> Some
                | None when valueType = typeof<bool> -> Some [ "0"; "1" ]
                | None -> None

            { name = snakeCase field.Name
              valueType = valueType
              nullable = isOption field.PropertyType
              sqlType = sqlType valueType
              allowedSqlValues = allowedSqlValues })

    let private optionValue (optionType: Type) value =
        let case, fields = FSharpValue.GetUnionFields(value, optionType)

        if case.GetFields().Length = 0 then
            box DBNull.Value
        else
            fields[0]

    let private storageValue valueType value =
        if valueType = typeof<bool> then
            box (if unbox<bool> value then 1L else 0L)
        elif Option.isSome (unionCases valueType) then
            box (unionName value)
        else
            value

    let values (rowType: Type) (row: obj) =
        Array.map2
            (fun (field: Reflection.PropertyInfo) value ->
                let inner = valueType field.PropertyType

                if isOption field.PropertyType then
                    let unwrapped = optionValue field.PropertyType value

                    if Convert.IsDBNull unwrapped then
                        unwrapped
                    else
                        storageValue inner unwrapped
                else
                    storageValue inner value)
            (FSharpType.GetRecordFields rowType)
            (FSharpValue.GetRecordFields row)

    let private readValue valueType (reader: SqliteDataReader) ordinal =
        if valueType = typeof<int64> then
            box (reader.GetInt64 ordinal)
        elif valueType = typeof<string> then
            box (reader.GetString ordinal)
        elif valueType = typeof<byte[]> then
            box (reader.GetFieldValue<byte[]> ordinal)
        elif valueType = typeof<bool> then
            box (reader.GetInt64 ordinal = 1L)
        elif Option.isSome (unionCases valueType) then
            let stored = reader.GetString ordinal

            valueType
            |> FSharpType.GetUnionCases
            |> Array.tryFind (fun case -> snakeCase case.Name = stored)
            |> Option.map (fun case -> FSharpValue.MakeUnion(case, [||]))
            |> Option.defaultWith (fun () -> invalidOp (sprintf "invalid %s value '%s'" valueType.Name stored))
        else
            invalidOp (sprintf "unsupported storage field type %s" valueType.FullName)

    let private option (valueType: Type) (value: obj option) =
        let optionType = optionDefinition.MakeGenericType [| valueType |]

        let case =
            FSharpType.GetUnionCases optionType
            |> Array.find (fun candidate -> candidate.GetFields().Length = (if Option.isSome value then 1 else 0))

        FSharpValue.MakeUnion(case, value |> Option.toArray)

    let read (rowType: Type) (reader: SqliteDataReader) =
        let fields = FSharpType.GetRecordFields rowType
        let columns = columns rowType

        let values =
            Array.map2
                (fun (field: Reflection.PropertyInfo) (column: RowColumn) ->
                    let ordinal = reader.GetOrdinal column.name

                    if reader.IsDBNull ordinal then
                        if column.nullable then
                            option column.valueType None
                        else
                            invalidOp (sprintf "required column %s is null" column.name)
                    else
                        let value = readValue column.valueType reader ordinal

                        if isOption field.PropertyType then
                            option column.valueType (Some value)
                        else
                            value)
                fields
                columns

        FSharpValue.MakeRecord(rowType, values)

module RowCodec =

    let private quote (value: string) =
        "\"" + value.Replace("\"", "\"\"") + "\""

    let private columns<'row> () = RowShape.columns typeof<'row>

    let unionText value = RowShape.unionName (box value)

    let insertSql<'row> table =
        let columns = columns<'row> ()

        let names = columns |> Array.map (_.name >> quote) |> String.concat ", "

        let parameters =
            columns |> Array.map (fun column -> "@" + column.name) |> String.concat ", "

        sprintf "INSERT INTO %s (%s) VALUES (%s);" (quote table) names parameters

    let selectSql<'row> table =
        let names = columns<'row> () |> Array.map (_.name >> quote) |> String.concat ", "

        sprintf "SELECT %s FROM %s" names (quote table)

    let bind<'row> (command: SqliteCommand) (row: 'row) =
        let columns = columns<'row> ()
        let values = RowShape.values typeof<'row> (box row)

        Array.iter2
            (fun column value ->
                let parameter = command.CreateParameter()
                parameter.ParameterName <- "@" + column.name
                parameter.Value <- value
                command.Parameters.Add parameter |> ignore)
            columns
            values

    let read<'row> (reader: SqliteDataReader) =
        RowShape.read typeof<'row> reader :?> 'row

type private ForeignKey =
    { columns: string list
      targetTable: string
      targetColumns: string list
      onDelete: string option }

type private Index =
    { name: string
      columns: string list
      unique: bool
      condition: string option }

type private Table =
    { name: string
      rowType: Type
      primaryKey: string list
      unique: string list list
      foreignKeys: ForeignKey list
      checks: string list
      indexes: Index list }

module TypedSchema =

    let private quote (value: string) =
        "\"" + value.Replace("\"", "\"\"") + "\""

    let private index name columns unique condition : Index =
        { name = name
          columns = columns
          unique = unique
          condition = condition }

    let private foreignKey columns targetTable targetColumns onDelete : ForeignKey =
        { columns = columns
          targetTable = targetTable
          targetColumns = targetColumns
          onDelete = onDelete }

    let private table name rowType primaryKey unique foreignKeys checks indexes : Table =
        { name = name
          rowType = rowType
          primaryKey = primaryKey
          unique = unique
          foreignKeys = foreignKeys
          checks = checks
          indexes = indexes }

    let private tables =
        [ table
              "state"
              typeof<StateRow>
              [ "id" ]
              []
              []
              [ "id = 'current'"
                "revision >= 0"
                "next_position > 0"
                "next_publication_position > 0"
                "event_schedule_position >= 0"
                "event_schedule_ceiling >= event_schedule_position"
                "operation_schedule_position >= 0"
                "operation_schedule_ceiling >= operation_schedule_position"
                "reminder_schedule_position >= 0"
                "reminder_schedule_ceiling >= reminder_schedule_position" ]
              []
          table "threads" typeof<ThreadRow> [ "id" ] [] [] [ "revision >= 0"; "length(payload) > 0" ] []
          table
              "events"
              typeof<EventRow>
              [ "id" ]
              [ [ "position" ]; [ "id"; "thread_id" ] ]
              []
              [ "position > 0"
                "history_position IS NULL OR history_position > 0"
                "(state = 'settled') = (history_position IS NOT NULL)"
                "length(source) > 0"
                "length(payload_digest) = 64"
                "payload_digest NOT GLOB '*[^0-9a-f]*'"
                "detail_available = 1 OR length(payload) = 0" ]
              [ index "events_ready_position" [ "state"; "position" ] false (Some "state = 'ready'") ]
          table
              "operations"
              typeof<OperationRow>
              [ "id" ]
              [ [ "position" ]; [ "id"; "event_id"; "thread_id" ] ]
              [ foreignKey [ "event_id"; "thread_id" ] "events" [ "id"; "thread_id" ] (Some "CASCADE")
                foreignKey
                    [ "parent_id"; "event_id"; "thread_id" ]
                    "operations"
                    [ "id"; "event_id"; "thread_id" ]
                    (Some "CASCADE") ]
              [ "position > 0"
                "parent_position IS NULL OR parent_position >= 0"
                "detail_available = 1 OR length(payload) = 0"
                "(kind = 'model') = (parent_id IS NULL)"
                "(parent_id IS NULL) = (parent_position IS NULL)"
                "(state = 'waiting') = (due_at IS NOT NULL)" ]
              [ index
                    "operations_ready_position"
                    [ "state"; "due_at"; "position" ]
                    false
                    (Some "state IN ('ready', 'waiting')")
                index
                    "operations_parent_position"
                    [ "parent_id"; "parent_position" ]
                    true
                    (Some "parent_id IS NOT NULL")
                index "operations_subject" [ "subject_id" ] true (Some "subject_id IS NOT NULL") ]
          table
              "attempts"
              typeof<AttemptRow>
              [ "operation_id"; "number" ]
              []
              [ foreignKey [ "operation_id" ] "operations" [ "id" ] (Some "CASCADE") ]
              [ "number > 0"; "(state = 'running') = (completed_at IS NULL)" ]
              [ index "attempts_state" [ "state"; "started_at" ] false (Some "state = 'running'") ]
          table
              "observations"
              typeof<ObservationRow>
              [ "id" ]
              [ [ "position" ] ]
              [ foreignKey [ "operation_id" ] "operations" [ "id" ] (Some "CASCADE")
                foreignKey [ "operation_id"; "attempt_number" ] "attempts" [ "operation_id"; "number" ] None ]
              [ "position > 0"
                "attempt_number IS NULL OR attempt_number > 0"
                "detail_available = 1 OR length(payload) = 0"
                "(outcome = 'notification') = (attempt_number IS NULL)" ]
              [ index "observations_operation_position" [ "operation_id"; "position" ] false None ]
          table
              "content_objects"
              typeof<ContentObjectRow>
              [ "digest" ]
              [ [ "position" ] ]
              []
              [ "position > 0"; "byte_length >= 0" ]
              [] ]

    let private key columns =
        columns |> List.map quote |> String.concat ", "

    let private createTable table =
        let columns =
            table.rowType
            |> RowShape.columns
            |> Array.map (fun column ->
                sprintf "%s %s%s" (quote column.name) column.sqlType (if column.nullable then "" else " NOT NULL"))
            |> Array.toList

        let primaryKey = "PRIMARY KEY (" + key table.primaryKey + ")"

        let unique =
            table.unique |> List.map (fun columns -> "UNIQUE (" + key columns + ")")

        let foreignKeys =
            table.foreignKeys
            |> List.map (fun foreignKey ->
                "FOREIGN KEY ("
                + key foreignKey.columns
                + ") REFERENCES "
                + quote foreignKey.targetTable
                + " ("
                + key foreignKey.targetColumns
                + ")"
                + (foreignKey.onDelete
                   |> Option.map (fun value -> " ON DELETE " + value)
                   |> Option.defaultValue ""))

        let derivedChecks =
            table.rowType
            |> RowShape.columns
            |> Array.choose (fun column ->
                column.allowedSqlValues
                |> Option.map (fun values ->
                    "CHECK (" + quote column.name + " IN (" + String.concat ", " values + "))"))
            |> Array.toList

        let checks = table.checks |> List.map (fun condition -> "CHECK (" + condition + ")")

        sprintf
            "CREATE TABLE %s (%s) STRICT"
            (quote table.name)
            (String.concat ", " (columns @ [ primaryKey ] @ unique @ foreignKeys @ derivedChecks @ checks))

    let private createIndex (table: Table) (index: Index) =
        "CREATE "
        + (if index.unique then "UNIQUE " else "")
        + "INDEX "
        + quote index.name
        + " ON "
        + quote table.name
        + " ("
        + key index.columns
        + ")"
        + (index.condition
           |> Option.map (fun value -> " WHERE " + value)
           |> Option.defaultValue "")

    let private statements =
        [ yield! tables |> List.map (fun table -> "table", table.name, createTable table)

          for table in tables do
              for index in table.indexes do
                  yield "index", index.name, createIndex table index ]

    let private execute (connection: SqliteConnection) transaction sql =
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- sql
        command.ExecuteNonQuery() |> ignore

    let private catalog (connection: SqliteConnection) =
        use command = connection.CreateCommand()

        command.CommandText <-
            "SELECT type, name, sql FROM sqlite_schema WHERE name NOT LIKE 'sqlite_%' AND type IN ('table', 'index') AND sql IS NOT NULL ORDER BY type, name;"

        use reader = command.ExecuteReader()
        let values = ResizeArray<string * string * string>()

        while reader.Read() do
            values.Add(reader.GetString 0, reader.GetString 1, reader.GetString 2)

        List.ofSeq values

    let validate connection =
        let expected = statements |> List.sortBy (fun (kind, name, _) -> kind, name)
        let actual = catalog connection

        if actual <> expected then
            Error(sprintf "unexpected SQLite catalog: %A" actual)
        else
            use foreignKeys = connection.CreateCommand()
            foreignKeys.CommandText <- "PRAGMA foreign_key_check;"
            use reader = foreignKeys.ExecuteReader()

            if reader.Read() then
                Error "SQLite foreign-key validation failed"
            else
                Ok()

    let create (connection: SqliteConnection) =
        use foreignKeys = connection.CreateCommand()
        foreignKeys.CommandText <- "PRAGMA foreign_keys = ON;"
        foreignKeys.ExecuteNonQuery() |> ignore

        use transaction = connection.BeginTransaction()

        for _, _, sql in statements do
            execute connection transaction sql

        transaction.Commit()

        match validate connection with
        | Ok() -> ()
        | Error error -> invalidOp error
