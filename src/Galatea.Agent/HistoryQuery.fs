namespace Galatea.Agent

open System
open System.Collections.Frozen
open System.Globalization
open System.Text
open System.Text.Encodings.Web
open System.Text.Json
open System.Text.RegularExpressions
open System.Threading
open Microsoft.Data.Sqlite
open SQLitePCL

module internal HistoryQuery =
    let sqlBytes = 16_384
    let deadline = TimeSpan.FromSeconds 2.

    let private names (values: string list) =
        values.ToFrozenSet(StringComparer.OrdinalIgnoreCase)

    let private tables =
        names
            [
                "sessions"
                "messages"
                "tasks"
                "worktrees"
                "messages_fts"
                "json_each"
                "json_tree"
                "messages_fts_data"
                "messages_fts_idx"
                "messages_fts_content"
                "messages_fts_docsize"
                "messages_fts_config"
            ]

    let private functions =
        names
            [
                "abs"
                "avg"
                "char"
                "coalesce"
                "count"
                "dense_rank"
                "first_value"
                "format"
                "group_concat"
                "ifnull"
                "iif"
                "instr"
                "json"
                "json_array"
                "json_array_length"
                "json_extract"
                "json_group_array"
                "json_group_object"
                "json_object"
                "json_type"
                "json_valid"
                "glob"
                "hex"
                "lag"
                "last_value"
                "lead"
                "length"
                "like"
                "lower"
                "ltrim"
                "max"
                "min"
                "nullif"
                "octet_length"
                "printf"
                "rank"
                "replace"
                "round"
                "row_number"
                "rtrim"
                "substr"
                "substring"
                "sum"
                "total"
                "trim"
                "typeof"
                "unicode"
                "upper"
                "date"
                "datetime"
                "julianday"
                "time"
                "strftime"
                "unixepoch"
                "match"
                "bm25"
                "snippet"
                "highlight"
                "contains_ci"
                "regexp"
                "->"
                "->>"
            ]

    let private authorize =
        strdelegate_authorizer (fun _ action first second database _ ->
            let allowed =
                match action with
                | raw.SQLITE_SELECT
                | raw.SQLITE_RECURSIVE -> true
                | raw.SQLITE_READ ->
                    // SQLite omits the database for a table-only read (e.g. count(*)). Only main can contain these tables on this connection.
                    tables.Contains first
                    && (String.Equals(database, "main", StringComparison.OrdinalIgnoreCase)
                        || (isNull database && second = ""))
                | raw.SQLITE_PRAGMA ->
                    String.Equals(first, "data_version", StringComparison.OrdinalIgnoreCase)
                    && isNull second
                    && (isNull database
                        || String.Equals(database, "main", StringComparison.OrdinalIgnoreCase))
                | raw.SQLITE_FUNCTION -> functions.Contains second
                | _ -> false

            if allowed then raw.SQLITE_OK else raw.SQLITE_DENY)

    let private check handle code =
        SqliteException.ThrowExceptionForRC(code, handle)

    let private configure (connection: SqliteConnection) =
        let handle = connection.Handle
        raw.sqlite3_busy_timeout (handle, 50) |> check handle
        let mutable enabled = 0

        raw.sqlite3_db_config (handle, raw.SQLITE_DBCONFIG_DEFENSIVE, 1, &enabled)
        |> check handle

        raw.sqlite3_exec (handle, "PRAGMA query_only = ON; PRAGMA trusted_schema = OFF;")
        |> check handle

        for limit, value in
            [
                raw.SQLITE_LIMIT_SQL_LENGTH, sqlBytes
                raw.SQLITE_LIMIT_LENGTH, 33_554_432
                raw.SQLITE_LIMIT_COLUMN, 64
                raw.SQLITE_LIMIT_EXPR_DEPTH, 64
                raw.SQLITE_LIMIT_COMPOUND_SELECT, 16
                raw.SQLITE_LIMIT_VARIABLE_NUMBER, 16
                raw.SQLITE_LIMIT_LIKE_PATTERN_LENGTH, 256
                raw.SQLITE_LIMIT_ATTACHED, 0
                raw.SQLITE_LIMIT_WORKER_THREADS, 0
            ] do
            raw.sqlite3_limit (handle, limit, value) |> ignore

        // The provider's string conversion stops at an embedded NUL. Read the full SQLite UTF-8 values.
        let predicate f (left: byte array | null) (right: byte array | null) =
            match left, right with
            | null, _
            | _, null -> Nullable()
            | left, right ->
                Nullable(
                    if f (Encoding.UTF8.GetString left) (Encoding.UTF8.GetString right) then
                        1
                    else
                        0
                )

        connection.CreateFunction(
            "contains_ci",
            Func<_, _, _>(predicate (fun text literal -> text.Contains(literal, StringComparison.OrdinalIgnoreCase))),
            true
        )

        let matches (pattern: string) (text: string) =
            if pattern.Length > 512 then
                invalidArg (nameof pattern) "REGEXP patterns are limited to 512 characters."

            Regex.IsMatch(
                text,
                pattern,
                RegexOptions.NonBacktracking ||| RegexOptions.CultureInvariant,
                TimeSpan.FromMilliseconds 100.
            )

        connection.CreateFunction("regexp", Func<_, _, _>(predicate matches), true)

    let private blockCommentEnd = "*/"B

    let private trailingTrivia (tail: ReadOnlySpan<byte>) =
        let mutable i = 0

        while i < tail.Length do
            match char tail[i] with
            | ' '
            | '\t'
            | '\n'
            | '\u000b'
            | '\u000c'
            | '\r' -> i <- i + 1
            | '-' when i + 1 < tail.Length && tail[i + 1] = byte '-' ->
                let newline = tail.Slice(i + 2).IndexOf(byte '\n')
                i <- if newline < 0 then tail.Length else i + 3 + newline
            | '/' when i + 1 < tail.Length && tail[i + 1] = byte '*' ->
                let close = tail.Slice(i + 2).IndexOf(ReadOnlySpan blockCommentEnd)
                i <- if close < 0 then tail.Length else i + 4 + close
            | _ -> i <- tail.Length + 1

        i = tail.Length

    type private Cell =
        | Encoded of string
        | TooLarge
        | Unsupported of string

    let private jsonOptions =
        JsonWriterOptions(Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping)

    // The relaxed encoder still escapes supplementary scalars. Skip escaped backslashes in literal SQL text.
    let private surrogateEscapes =
        Regex(@"\\\\|\\uD[89AB][0-9A-F]{2}\\uD[C-F][0-9A-F]{2}", RegexOptions.CultureInvariant)

    let private encode write =
        let json = JsonOutput.renderWith jsonOptions write

        if json.Contains(@"\uD", StringComparison.Ordinal) then
            surrogateEscapes.Replace(json, fun m -> if m.Length = 2 then m.Value else Regex.Unescape m.Value)
        else
            json

    let private cell stmt index remaining =
        match raw.sqlite3_column_type (stmt, index) with
        | raw.SQLITE_NULL -> Encoded "null"
        | raw.SQLITE_INTEGER -> Encoded((raw.sqlite3_column_int64 (stmt, index)).ToString(CultureInfo.InvariantCulture))
        | raw.SQLITE_FLOAT ->
            let value = raw.sqlite3_column_double (stmt, index)

            if Double.IsFinite value then
                Encoded(JsonOutput.render (fun w -> w.WriteNumberValue value))
            else
                Unsupported "Non-finite numbers cannot be represented in JSON."
        | raw.SQLITE_TEXT ->
            if
                remaining < 2
                || int64 (raw.sqlite3_column_bytes (stmt, index)) > int64 remaining * 4L
            then
                TooLarge
            else
                Encoded(encode (JsonOutput.text (Encoding.UTF8.GetString(raw.sqlite3_column_blob (stmt, index)))))
        | _ -> Unsupported "BLOB values cannot be returned by session_query."

    let private results handle stmt maxChars interrupted =
        let count = raw.sqlite3_column_count stmt

        let columns =
            Array.init count (fun i -> raw.sqlite3_column_name(stmt, i).utf8_to_string())

        let output =
            StringBuilder("{\"columns\":")
                .Append(encode (JsonOutput.items JsonOutput.text columns))
                .Append(",\"rows\":[")

        let partialEnd = "],\"truncated\":true}"
        let fullEnd = "],\"truncated\":false}"

        let finish length (ending: string) =
            if interrupted () then
                Error "History query interrupted."
            elif length > maxChars - ending.Length then
                Error "History columns exceed the inline limit."
            else
                output.Length <- length
                Ok(output.Append(ending).ToString())

        let rec appendCells index =
            if index = count then
                output.Append(']') |> ignore
                Ok true
            else
                if index > 0 then
                    output.Append(',') |> ignore

                let remaining = maxChars - output.Length - partialEnd.Length - 1

                match cell stmt index remaining with
                | Encoded value when value.Length <= remaining ->
                    output.Append(value) |> ignore
                    appendCells (index + 1)
                | Encoded _
                | TooLarge -> Ok false
                | Unsupported reason -> Error reason

        let rec readRows rows previous =
            if interrupted () then
                Error "History query interrupted."
            else
                match raw.sqlite3_step stmt with
                | raw.SQLITE_DONE when rows > 0 && output.Length > maxChars - fullEnd.Length ->
                    finish previous partialEnd
                | raw.SQLITE_DONE -> finish output.Length fullEnd
                | raw.SQLITE_ROW when rows = 200 -> finish output.Length partialEnd
                | raw.SQLITE_ROW ->
                    let start = output.Length
                    output.Append(if rows = 0 then "[" else ",[") |> ignore

                    match appendCells 0 with
                    | Ok true -> readRows (rows + 1) start
                    | Ok false -> finish start partialEnd
                    | Error reason -> Error reason
                | raw.SQLITE_INTERRUPT -> Error "History query interrupted."
                | _ -> Error(raw.sqlite3_errmsg(handle).utf8_to_string())

        if output.Length > maxChars - partialEnd.Length then
            Error "History columns exceed the inline limit."
        else
            readRows 0 output.Length

    let private execute handle (current: Session) (sql: string) maxChars interrupted =
        let mutable stmt = Unchecked.defaultof<sqlite3_stmt>
        let mutable tail = ReadOnlySpan<byte>.Empty

        let code =
            raw.sqlite3_prepare_v3 (handle, ReadOnlySpan(Encoding.UTF8.GetBytes sql), 0u, &stmt, &tail)

        use statement = stmt
        check handle code

        if
            statement.IsInvalid
            || not (trailingTrivia tail)
            || raw.sqlite3_stmt_readonly statement = 0
            || raw.sqlite3_column_count statement <= 0
            || raw.sqlite3_stmt_isexplain statement <> 0
        then
            Error "Expected exactly one read-only SQL query."
        else
            let (SessionId id) = current.id
            let mutable valid = true

            for i in 1 .. raw.sqlite3_bind_parameter_count statement do
                match raw.sqlite3_bind_parameter_name(statement, i).utf8_to_string() with
                | "$session_id" -> raw.sqlite3_bind_text (statement, i, id) |> check handle
                | "$workdir" ->
                    (match current.settings.directory with
                     | Some path -> raw.sqlite3_bind_text (statement, i, path)
                     | None -> raw.sqlite3_bind_null (statement, i))
                    |> check handle
                | _ -> valid <- false

            if valid then
                results handle statement maxChars interrupted
            else
                Error "Only $session_id and $workdir parameters are supported."

    let run path current sql maxChars (cancellation: CancellationToken) interrupted (activeQueries: byref<int>) =
        try
            use connection =
                new SqliteConnection(
                    SqliteConnectionStringBuilder(
                        DataSource = path,
                        Mode = SqliteOpenMode.ReadOnly,
                        Cache = SqliteCacheMode.Private,
                        Pooling = false
                    )
                        .ToString()
                )

            connection.Open()
            let handle = connection.Handle
            use registration = cancellation.Register(fun () -> raw.sqlite3_interrupt handle)
            configure connection

            raw.sqlite3_progress_handler (
                handle,
                1000,
                delegate_progress (fun _ -> if interrupted () then 1 else 0),
                (null: objnull)
            )
            // Connect FTS5 before authorization: its schema initialization requires SQLite metadata access.
            raw.sqlite3_exec (handle, "BEGIN DEFERRED; SELECT rowid FROM main.messages_fts LIMIT 0;")
            |> check handle

            raw.sqlite3_set_authorizer (handle, authorize, (null: objnull)) |> check handle
            // Closing this private, non-pooled connection rolls back the read transaction on every exit.
            Interlocked.Increment(&activeQueries) |> ignore

            try
                execute handle current sql maxChars interrupted
            finally
                Interlocked.Decrement(&activeQueries) |> ignore
        with :? SqliteException as failure ->
            Error(
                if interrupted () then
                    "History query interrupted."
                else
                    failure.Message
            )
