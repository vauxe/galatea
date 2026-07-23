namespace Galatea.App

open System
open System.Globalization
open Galatea.Core
open Galatea.Runtime

// The wakes table is a rebuildable projection. A successful wake call records its absolute instant in the call args;
// the table advances after ToolResolved commits and is reconstructed from that ledger after a crash.
module FileWake =

    // The one wake-argument parser, used by execution and replay alike so the rebuilt projection cannot drift from
    // what the tool accepted (the same rule memory follows with parseRemember). JSON Schema's `integer` is a
    // mathematical value, not a lexical form: 1, 1.0, and 1e0 are equivalent. Parsing the raw token preserves the
    // exact Int64 value instead of routing an absolute instant through floating point.
    let parseArgs (raw: string) : Result<Instant, string> =
        match MachineJson.parseObject "wake arguments" raw with
        | Error reason -> Error reason
        | Ok root ->
            match root.EnumerateObject() |> Seq.tryFind (fun property -> property.Name <> "at") with
            | Some property -> Error(sprintf "wake does not accept field '%s'" property.Name)
            | None ->
                match root.TryGetProperty "at" with
                | false, _ -> Error "wake requires field 'at'"
                | true, value when value.ValueKind = Text.Json.JsonValueKind.Number ->
                    let styles =
                        NumberStyles.AllowLeadingSign
                        ||| NumberStyles.AllowDecimalPoint
                        ||| NumberStyles.AllowExponent

                    match Int64.TryParse(value.GetRawText(), styles, CultureInfo.InvariantCulture) with
                    | true, milliseconds when milliseconds >= 0L -> Ok(Instant milliseconds)
                    | _ -> Error "wake field 'at' must be an integer between 0 and 9223372036854775807"
                | _ -> Error "wake field 'at' must be an integer"

    let private instantOfResolvedCall (call: ToolCall) outcome =
        match call.contract.name, outcome with
        | ToolName "wake", Returned _ -> let (ToolArgs raw) = call.args in parseArgs raw |> Result.toOption
        | _ -> None

    let private foldWake (armed, consumed) record resolved =
        match resolved with
        | Some(call, outcome) ->
            match instantOfResolvedCall call outcome with
            | Some instant when not (Set.contains instant consumed) -> Set.add instant armed, consumed
            | Some _
            | None -> armed, consumed
        | None ->
            match WakeInput.tryInstant record.event with
            | Some instant -> Set.remove instant armed, Set.add instant consumed
            | None -> armed, consumed

    let current (records: SemanticRecord list) : Instant list =
        let armed, _ = records |> SemanticProjection.fold foldWake (Set.empty, Set.empty)

        Set.toList armed

    let private currentStore dir =
        let armed, _ = SemanticProjection.foldStore dir foldWake (Set.empty, Set.empty)

        Set.toList armed

    let projectResolved (dir: string) (_committedAt: int64) call outcome =
        task {
            match instantOfResolvedCall call outcome with
            | Some instant ->
                match Store.checkInput dir (WakeInput.create instant) with
                | Some(ExistingDuplicate _) -> ()
                | Some ExistingConflict -> invalidOp "a scheduled wake instant has conflicting input identity"
                | None -> Store.armWake dir instant
            | None -> ()
        }

    let private reconcileExpected dir expected =
        if Store.readWakes dir = expected then
            false
        else
            Store.replaceWakes dir expected
            true

    let reconcile (dir: string) (records: SemanticRecord list) = reconcileExpected dir (current records)

    let reconcileStore dir =
        reconcileExpected dir (currentStore dir)

// The projection composition every store-backed instance wires into its loop: curated memory previews the
// prospective standing frame; the memory and wake projections advance after the semantic outcome commits.
module InstanceProjection =

    let outcome (memory: CuratedMemory) (storeDir: string) : ToolOutcomeProjection =
        { previewStanding = FileMemory.previewResolvedStanding memory
          apply =
            fun committedAt call outcome ->
                task {
                    do! FileMemory.projectResolved memory committedAt call outcome
                    do! FileWake.projectResolved storeDir committedAt call outcome
                } }
