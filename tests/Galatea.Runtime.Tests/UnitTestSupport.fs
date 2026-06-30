module Galatea.Runtime.UnitTestSupport

open System
open System.IO
open System.Threading.Tasks
open System.Threading.Channels
open System.Collections.Generic
open Galatea.Core
open Galatea.Runtime
open Microsoft.Data.Sqlite

// ---- fixtures ----

let now0 = Instant 1000L
let s0 = State.initial
let msg text : Sender * Block list = (Sender "ada", [ Text text ]) // a person's perception, as the inbox / a Perceived carries it

let appendEvents dir count =
    for i in 1..count do
        Store.appendEvent dir i 0L (Perceived(msg (string i)))

let tmpDir () =
    let d = Path.Combine(Path.GetTempPath(), "galatea-test-" + Guid.NewGuid().ToString("N"))
    Store.init d
    d

let rawTmpDir () =
    Path.Combine(Path.GetTempPath(), "galatea-test-" + Guid.NewGuid().ToString("N"))

let internal sqliteConnection dir =
    let b = SqliteConnectionStringBuilder()
    b.DataSource <- Store.statePath dir
    let conn = new SqliteConnection(b.ToString())
    conn.Open()
    conn

let internal setEventJson dir seq json =
    use conn = sqliteConnection dir
    use cmd = conn.CreateCommand()
    cmd.CommandText <- "UPDATE events SET event_json = @json WHERE seq = @seq;"
    cmd.Parameters.AddWithValue("@json", json) |> ignore
    cmd.Parameters.AddWithValue("@seq", int64 seq) |> ignore
    cmd.ExecuteNonQuery() |> ignore

let internal setSnapshotJson dir json =
    use conn = sqliteConnection dir
    use cmd = conn.CreateCommand()
    cmd.CommandText <- "UPDATE snapshots SET state_json = @json WHERE id = 1;"
    cmd.Parameters.AddWithValue("@json", json) |> ignore
    cmd.ExecuteNonQuery() |> ignore

let internal setSnapshotWatermark dir watermark =
    use conn = sqliteConnection dir
    use cmd = conn.CreateCommand()
    cmd.CommandText <- "UPDATE snapshots SET watermark = @watermark WHERE id = 1;"
    cmd.Parameters.AddWithValue("@watermark", int64 watermark) |> ignore
    cmd.ExecuteNonQuery() |> ignore

let internal setOutboxEffectJson dir id json =
    use conn = sqliteConnection dir
    use cmd = conn.CreateCommand()
    cmd.CommandText <- "UPDATE outbox SET effect_json = @json WHERE id = @id;"
    cmd.Parameters.AddWithValue("@json", json) |> ignore
    cmd.Parameters.AddWithValue("@id", id) |> ignore
    cmd.ExecuteNonQuery() |> ignore

let internal setOutboxStoredOrder dir id seq idx =
    use conn = sqliteConnection dir
    use cmd = conn.CreateCommand()
    cmd.CommandText <- "UPDATE outbox SET seq = @seq, idx = @idx WHERE id = @id;"
    cmd.Parameters.AddWithValue("@seq", int64 seq) |> ignore
    cmd.Parameters.AddWithValue("@idx", int64 idx) |> ignore
    cmd.Parameters.AddWithValue("@id", id) |> ignore
    cmd.ExecuteNonQuery() |> ignore

let internal insertRawOutbox dir id seq idx effectJson status =
    use conn = sqliteConnection dir
    use cmd = conn.CreateCommand()
    cmd.CommandText <- "INSERT INTO outbox(id, seq, idx, effect_json, status) VALUES (@id, @seq, @idx, @effect_json, @status);"
    cmd.Parameters.AddWithValue("@id", id) |> ignore
    cmd.Parameters.AddWithValue("@seq", int64 seq) |> ignore
    cmd.Parameters.AddWithValue("@idx", int64 idx) |> ignore
    cmd.Parameters.AddWithValue("@effect_json", effectJson) |> ignore
    cmd.Parameters.AddWithValue("@status", status) |> ignore
    cmd.ExecuteNonQuery() |> ignore

let internal deleteEvent dir seq =
    use conn = sqliteConnection dir
    use cmd = conn.CreateCommand()
    cmd.CommandText <- "DELETE FROM events WHERE seq = @seq;"
    cmd.Parameters.AddWithValue("@seq", int64 seq) |> ignore
    cmd.ExecuteNonQuery() |> ignore

// the rendered tool results in a recent tail (Tool turns carry a Result block) — attribution + outcome
let internal toolResults (recent: Turn list) =
    recent
    |> List.collect (fun t -> t.content)
    |> List.choose (function Result(_, ToolRef tr, o) -> Some(tr, o) | _ -> None)
