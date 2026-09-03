namespace Galatea.Runtime

open System
open System.Globalization
open System.Security.Cryptography
open System.Text
open Galatea.Core
open Microsoft.Data.Sqlite
open Microsoft.FSharp.Reflection

[<RequireQualifiedAccess>]
type OperationKind =
    | Model
    | Capability

module OperationKind =
    let ofCall (_: CapabilityCall) = OperationKind.Capability

[<RequireQualifiedAccess>]
type OperationState =
    | Open
    | Settled
    | Blocked

type internal StateRow =
    { id: string
      revision: int64
      nextPosition: int64
      payload: byte[]
      updatedAt: int64 }

type internal ThreadRow =
    { id: string
      revision: int64
      payload: byte[] }

type internal EventRow =
    { id: string
      position: int64
      threadId: string
      kind: EventKind
      source: byte[]
      payloadDigest: string
      payload: byte[] option
      createdAt: int64 }

module internal PayloadDigest =

    let compute (payload: byte[]) =
        SHA256.HashData payload |> Convert.ToHexString |> _.ToLowerInvariant()

type internal OperationRow =
    { id: string
      position: int64
      threadId: string
      eventId: string
      subjectId: string option
      parentAttemptId: string option
      parentPosition: int64 option
      kind: OperationKind
      payload: byte[] option
      state: OperationState
      problem: byte[] option
      readyAt: int64
      adapter: string option
      fingerprint: string option
      replayPolicy: ReplayPolicy
      createsResultEvent: bool
      reservesReminderSlot: bool
      exclusionKey: string option
      createdAt: int64
      updatedAt: int64 }

type internal AttemptRow =
    { id: string
      position: int64
      operationId: string
      number: int64
      kind: AttemptKind
      adapter: string
      modelThreadId: string option
      exclusionKey: string option
      startedAt: int64
      deadline: int64
      completedAt: int64 option
      outcome: byte[] option
      modelRequest: byte[] option
      decision: byte[] option
      decisionOutcome: byte[] option }

type internal ContentObjectRow =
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

    let private reflectionFlags =
        Reflection.BindingFlags.Public ||| Reflection.BindingFlags.NonPublic

    let private requiredValue label (value: objnull) =
        match value with
        | null -> invalidOp (label + " is null")
        | value -> value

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
        if FSharpType.IsUnion(value, reflectionFlags) then
            let cases = FSharpType.GetUnionCases(value, reflectionFlags)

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

    let unionName (value: objnull) =
        let value = requiredValue "union value" value
        let case, _ = FSharpValue.GetUnionFields(value, value.GetType(), reflectionFlags)
        snakeCase case.Name

    let columns (rowType: Type) =
        if not (FSharpType.IsRecord(rowType, reflectionFlags)) then
            invalidArg "row" (sprintf "%s is not an F# record" rowType.FullName)

        FSharpType.GetRecordFields(rowType, reflectionFlags)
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

    let private optionValue (optionType: Type) (value: objnull) : objnull =
        let case, fields = FSharpValue.GetUnionFields(value, optionType, reflectionFlags)

        if case.GetFields().Length = 0 then
            box DBNull.Value
        else
            fields[0]

    let private storageValue valueType (value: objnull) : objnull =
        let value = requiredValue "row field" value

        if valueType = typeof<bool> then
            box (if unbox<bool> value then 1L else 0L)
        elif Option.isSome (unionCases valueType) then
            box (unionName value)
        else
            value

    let values (rowType: Type) (row: objnull) =
        let row = requiredValue "row" row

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
            (FSharpType.GetRecordFields(rowType, reflectionFlags))
            (FSharpValue.GetRecordFields(row, reflectionFlags))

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
            |> fun unionType -> FSharpType.GetUnionCases(unionType, reflectionFlags)
            |> Array.tryFind (fun case -> snakeCase case.Name = stored)
            |> Option.map (fun case -> FSharpValue.MakeUnion(case, [||], reflectionFlags))
            |> Option.defaultWith (fun () -> invalidOp (sprintf "invalid %s value '%s'" valueType.Name stored))
        else
            invalidOp (sprintf "unsupported storage field type %s" valueType.FullName)

    let private option (valueType: Type) (value: objnull option) =
        let optionType = optionDefinition.MakeGenericType [| valueType |]

        let case =
            FSharpType.GetUnionCases(optionType, reflectionFlags)
            |> Array.find (fun candidate -> candidate.GetFields().Length = (if Option.isSome value then 1 else 0))

        FSharpValue.MakeUnion(case, value |> Option.toArray, reflectionFlags)

    let read (rowType: Type) (reader: SqliteDataReader) =
        let fields = FSharpType.GetRecordFields(rowType, reflectionFlags)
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

        FSharpValue.MakeRecord(rowType, values, reflectionFlags)

module internal RowCodec =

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

module internal AgentStoreSchema =

    [<Literal>]
    let internal operationsReadyIndex = "operations_ready_position"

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
        [ table "state" typeof<StateRow> [ "id" ] [] [] [ "id = 'current'"; "revision >= 0"; "next_position > 0" ] []
          table "threads" typeof<ThreadRow> [ "id" ] [] [] [ "revision >= 0"; "length(payload) > 0" ] []
          table
              "events"
              typeof<EventRow>
              [ "id" ]
              [ [ "position" ]; [ "id"; "thread_id" ] ]
              [ foreignKey [ "thread_id" ] "threads" [ "id" ] None ]
              [ "position > 0"
                "length(source) > 0"
                "length(payload_digest) = 64"
                "payload_digest NOT GLOB '*[^0-9a-f]*'"
                "payload IS NULL OR length(payload) > 0" ]
              [ index "events_thread_position" [ "thread_id"; "position" ] false None ]
          table
              "operations"
              typeof<OperationRow>
              [ "id" ]
              [ [ "position" ] ]
              [ foreignKey [ "event_id"; "thread_id" ] "events" [ "id"; "thread_id" ] (Some "CASCADE")
                foreignKey [ "parent_attempt_id" ] "attempts" [ "id" ] None ]
              [ "position > 0"
                "parent_position IS NULL OR parent_position >= 0"
                "payload IS NULL OR length(payload) > 0"
                "(kind = 'model') = (parent_attempt_id IS NULL)"
                "(parent_attempt_id IS NULL) = (parent_position IS NULL)"
                "(kind = 'model') = (adapter IS NULL)"
                "(kind = 'model') = (fingerprint IS NULL)"
                "fingerprint IS NULL OR (length(fingerprint) = 64 AND fingerprint NOT GLOB '*[^0-9a-f]*')"
                "reserves_reminder_slot = 0 OR (kind = 'capability' AND subject_id IS NOT NULL)"
                "(state = 'blocked') = (problem IS NOT NULL)" ]
              [ index operationsReadyIndex [ "ready_at"; "position" ] false (Some "state = 'open'")
                index "operations_thread_position" [ "thread_id"; "position" ] false None
                index
                    "operations_unsettled_facts"
                    [ "position"; "kind"; "creates_result_event"; "reserves_reminder_slot" ]
                    false
                    (Some "state <> 'settled'")
                index
                    "operations_parent_position"
                    [ "parent_attempt_id"; "parent_position" ]
                    true
                    (Some "parent_attempt_id IS NOT NULL")
                index "operations_subject" [ "subject_id" ] true (Some "subject_id IS NOT NULL AND state <> 'settled'") ]
          table
              "attempts"
              typeof<AttemptRow>
              [ "id" ]
              [ [ "position" ]; [ "operation_id"; "number" ] ]
              [ foreignKey [ "operation_id" ] "operations" [ "id" ] (Some "CASCADE") ]
              [ "position > 0"
                "number > 0"
                "length(adapter) > 0"
                "deadline >= started_at"
                "(completed_at IS NULL) = (outcome IS NULL)"
                "completed_at IS NULL OR completed_at >= started_at"
                "(model_thread_id IS NULL) = (model_request IS NULL)"
                "(decision IS NULL) = (decision_outcome IS NULL)" ]
              [ index "attempts_running_operation" [ "operation_id" ] true (Some "completed_at IS NULL")
                index
                    "attempts_running_model_thread"
                    [ "model_thread_id" ]
                    true
                    (Some "completed_at IS NULL AND model_thread_id IS NOT NULL")
                index
                    "attempts_running_exclusion"
                    [ "exclusion_key" ]
                    true
                    (Some "completed_at IS NULL AND exclusion_key IS NOT NULL") ]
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
