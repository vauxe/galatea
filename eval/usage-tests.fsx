#r "Galatea.Eval/bin/Debug/net10.0/Microsoft.Data.Sqlite.dll"
#r "Galatea.Eval/bin/Debug/net10.0/SQLitePCLRaw.core.dll"
#r "Galatea.Eval/bin/Debug/net10.0/SQLitePCLRaw.provider.e_sqlite3.dll"
#r "Galatea.Eval/bin/Debug/net10.0/Galatea.Eval.dll"

open System
open System.IO
open System.Runtime.InteropServices
open System.Text
open System.Text.Json.Nodes
open Microsoft.Data.Sqlite
open Galatea.Eval.LiveScenarios

// F# Interactive does not use the executable's deps.json to resolve native assets.
NativeLibrary.SetDllImportResolver(
    typeof<SQLitePCL.SQLite3Provider_e_sqlite3>.Assembly,
    DllImportResolver(fun name _ _ ->
        if name = "e_sqlite3" then
            let file =
                if OperatingSystem.IsWindows() then "e_sqlite3.dll"
                elif OperatingSystem.IsMacOS() then "libe_sqlite3.dylib"
                else "libe_sqlite3.so"

            NativeLibrary.Load(
                Path.Combine(
                    __SOURCE_DIRECTORY__,
                    "Galatea.Eval/bin/Debug/net10.0/runtimes",
                    RuntimeInformation.RuntimeIdentifier,
                    "native",
                    file
                )
            )
        else
            IntPtr.Zero)
)

let root =
    Path.Combine(Path.GetTempPath(), "galatea-eval-usage-" + Guid.NewGuid().ToString("N"))

Directory.CreateDirectory(Path.Combine(root, "store")) |> ignore

let assertThat condition message =
    if not condition then
        failwith message

let integer (summary: JsonObject) (name: string) =
    Int64.Parse((summary[name] |> nonNull).ToJsonString())

try
    use connection =
        new SqliteConnection(
            SqliteConnectionStringBuilder(DataSource = Path.Combine(root, "store", "agent.sqlite"), Pooling = false)
                .ToString()
        )

    connection.Open()

    let execute sql parameters =
        use command = connection.CreateCommand()
        command.CommandText <- sql

        for name, value in parameters do
            command.Parameters.AddWithValue(name, value) |> ignore

        command.ExecuteNonQuery() |> ignore

    execute "create table calls(id text, kind text, state text, metadata blob)" []
    execute "create table attempts(call_id text, purpose text, charge integer, metadata blob)" []

    let empty = summarizeUsage root
    assertThat (integer empty "model_attempts" = 0L && integer empty "actual_tokens" = 0L) "Empty usage must be zero."

    assertThat
        (isNull empty["initial_reserved_tokens"] && isNull empty["cost"])
        "Unrecorded reservation and cost stay unknown."

    let call id kind state name =
        execute
            "insert into calls values(@id,@kind,@state,@metadata)"
            [ "@id", box id
              "@kind", box kind
              "@state", box state
              "@metadata", box (Encoding.UTF8.GetBytes(sprintf "{\"name\":\"%s\"}" name)) ]

    let attempt id purpose charge usage =
        execute
            "insert into attempts values(@call,@purpose,@charge,@metadata)"
            [ "@call", box id
              "@purpose", purpose |> Option.map box |> Option.defaultValue (box DBNull.Value)
              "@charge", box charge
              "@metadata", box (Encoding.UTF8.GetBytes("{\"usage\":" + usage + "}")) ]

    for id in [ "model-1"; "model-2" ] do
        call id "model" "settled" "model"

    call "check" "tool" "settled" "check"
    call "read" "tool" "settled" "open"
    attempt "check" None 0L "null"
    attempt "check" None 0L "null"
    attempt "read" None 0L "null"

    attempt
        "model-1"
        (Some "respond")
        15L
        "{\"inputTokens\":10,\"outputTokens\":5,\"cacheReadTokens\":3,\"cacheWriteTokens\":0}"

    attempt "model-1" (Some "assess") 5L "{\"inputTokens\":4,\"outputTokens\":1}"

    attempt
        "model-2"
        (Some "compact")
        6L
        "{\"inputTokens\":5,\"outputTokens\":1,\"cacheReadTokens\":0,\"cacheWriteTokens\":2}"

    let known = summarizeUsage root
    assertThat (integer known "model_request_attempts" = 3L) "Requests count Attempts, including repeated Calls."

    for name in
        [ "response_attempts"
          "assessment_attempts"
          "compaction_attempts"
          "tool_check_calls" ] do
        assertThat (integer known name = 1L) (name + " must be independently counted.")

    assertThat (integer known "tool_check_attempts" = 2L) "Check retries must be counted without counting other tools."

    assertThat
        (integer known "tokens_charged" = 26L && integer known "actual_tokens" = 26L)
        "Known totals must use recorded usage."

    assertThat
        (integer known "cached_input_tokens" = 3L
         && integer known "cache_write_tokens" = 2L)
        "Known cache usage must be retained."

    assertThat
        (integer known "unknown_cached_input_attempts" = 1L
         && integer known "unknown_cache_write_attempts" = 1L)
        "Absent cache measurements must remain unknown."

    attempt "model-2" (Some "respond") 300L "{\"inputTokens\":7}"
    attempt "model-2" None 100L "null"
    let partial = summarizeUsage root

    assertThat
        (integer partial "model_attempts" = 5L
         && integer partial "model_request_attempts" = 4L
         && integer partial "unknown_model_purpose_attempts" = 1L)
        "An Attempt without request purpose must not become a confirmed request."

    assertThat
        (integer partial "input_tokens" = 26L && integer partial "output_tokens" = 7L)
        "Partial reported usage must retain known components."

    assertThat
        (integer partial "unknown_usage_attempts" = 2L
         && integer partial "tokens_charged" = 426L
         && integer partial "unknown_usage_charged_tokens" = 400L)
        "Unknown usage must retain its current budget charge separately."

    assertThat
        (isNull partial["actual_tokens"]
         && isNull partial["initial_reserved_tokens"]
         && isNull partial["cost"])
        "Incomplete actual usage, overwritten reservations, and unpriced costs must remain null."

    printfn "Evaluation usage checks passed."
finally
    Directory.Delete(root, true)
