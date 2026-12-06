module Galatea.TestSupport

// Shared test helpers and runner configuration, linked into every test project.

open System
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto

/// Await cleanup even when a task test fails; cleanup failures follow ordinary finally semantics.
let withAsyncCleanup (body: unit -> Task<'T>) (cleanup: unit -> Task<unit>) =
    task {
        use _owned =
            { new IAsyncDisposable with
                member _.DisposeAsync() = ValueTask(cleanup () :> Task)
            }

        return! body ()
    }

let throwsTask<'T when 'T :> exn> (action: unit -> Task<unit>) message =
    task {
        let! thrown =
            task {
                try
                    do! action ()
                    return None
                with failure ->
                    return Some failure
            }

        match thrown with
        | Some(:? 'T) -> ()
        | Some failure -> failtestf "%s Expected %s; received %O." message typeof<'T>.FullName failure
        | None -> failtestf "%s Expected %s; no exception was raised." message typeof<'T>.FullName
    }

let waitUntil timeout (sample: CancellationToken -> Task<bool>) message =
    task {
        use deadline = new CancellationTokenSource(timeout: TimeSpan)
        let mutable ready = false

        try
            while not ready do
                deadline.Token.ThrowIfCancellationRequested()
                let! value = (sample deadline.Token).WaitAsync(deadline.Token)
                ready <- value

                if not ready then
                    do! Task.Delay(10, deadline.Token)
        with :? OperationCanceledException when deadline.IsCancellationRequested ->
            failtest message
    }

/// Await gates and deadlines without occupying a shared test worker.
[<AbstractClass; Sealed>]
type TestWait private () =
    static member ForSignal(handle: WaitHandle, timeout: TimeSpan) =
        task {
            let completion =
                TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)

            let registration =
                ThreadPool.RegisterWaitForSingleObject(
                    handle,
                    WaitOrTimerCallback(fun _ expired -> completion.TrySetResult(not expired) |> ignore),
                    (null: objnull),
                    timeout,
                    true
                )

            try
                return! completion.Task
            finally
                registration.Unregister(null) |> ignore
        }

    static member ForTask(work: Task, timeout: TimeSpan) =
        task {
            use stop = new CancellationTokenSource()
            let delay = Task.Delay(timeout, stop.Token)
            let! finished = Task.WhenAny(work, delay)

            if obj.ReferenceEquals(finished, work) then
                stop.Cancel()
                do! work
                return true
            else
                return false
        }

    static member ForTask(work: Task, timeout: int) =
        TestWait.ForTask(work, TimeSpan.FromMilliseconds(float timeout))

    static member Until(predicate: unit -> bool, timeout: TimeSpan) =
        task {
            let elapsed = System.Diagnostics.Stopwatch.StartNew()
            let mutable ready = predicate ()

            while not ready && elapsed.Elapsed < timeout do
                do! Task.Delay 1
                ready <- predicate ()

            return ready
        }

    static member Until(predicate: unit -> bool, timeout: int) =
        TestWait.Until(predicate, TimeSpan.FromMilliseconds(float timeout))

    static member ForExit(child: System.Diagnostics.Process, timeout: TimeSpan) =
        TestWait.ForTask(child.WaitForExitAsync(), timeout)

    static member ForExit(child: System.Diagnostics.Process, timeout: int) =
        TestWait.ForExit(child, TimeSpan.FromMilliseconds(float timeout))

    static member Exit(child: System.Diagnostics.Process) = child.WaitForExitAsync()

let private known = set [ "unit"; "integration"; "e2e"; "live" ]

let private kindsFor path =
    path
    |> List.take (max 0 (List.length path - 1))
    |> List.collect (fun label -> (label: string).Split([| '/'; '.' |]) |> Array.toList)
    |> Set.ofList
    |> Set.intersect known

let selectKind kind tests =
    let rec select path =
        function
        | TestCase _ as test ->
            if Set.contains kind (kindsFor path) then
                test
            else
                TestList([], Normal)
        | TestLabel(label, test, state) -> TestLabel(label, select (path @ [ label ]) test, state)
        | TestList(tests, state) -> TestList(List.map (select path) tests, state)
        | Test.Sequenced(order, test) -> Test.Sequenced(order, select path test)

    select [] tests

let testKinds tests =
    let cases = Test.toTestCodeList tests

    if Test.isFocused tests then
        Error "Focused tests are not allowed. Remove ftestCase, ftestList, or ftestProperty."
    elif List.isEmpty cases then
        Error "The test suite is empty."
    else
        cases
        |> List.fold
            (fun result test ->
                result
                |> Result.bind (fun kinds ->
                    let selected = kindsFor test.name

                    if selected.Count = 1 then
                        Ok(Set.union kinds selected)
                    else
                        Error(
                            sprintf
                                "Test %s must belong to exactly one of unit|integration|e2e|live."
                                (String.concat "/" test.name)
                        )))
            (Ok Set.empty)

let private arguments argv =
    let rec scan selected remaining kept =
        match remaining with
        | "--filter-test-list" :: kind :: rest when Set.contains kind known -> scan (Some kind) rest kept
        | "--filter-test-list" :: _ -> Error "--filter-test-list requires unit|integration|e2e|live."
        | argument :: rest -> scan selected rest (argument :: kept)
        | [] -> Ok(selected, kept |> List.rev |> List.toArray)

    scan None (Array.toList argv) []

// Bound process and socket pressure; tests that mutate process-wide state opt out locally.
let private expectoDefaults =
    // Expecto's filter supplies complete names to XML reporters instead of formatting name lists.
    [
        Parallel
        Parallel_Workers 4
        Fail_On_Focused_Tests
        Filter ""
        No_Spinner
        Colours 0
    ]

// The macOS per-user temp root is long and lies under the /var link. Production
// refuses linked authority roots, and terminal fixtures expect a short workdir,
// so test processes and their children use the physical /tmp, as on Linux CI.
let private usePhysicalTempRoot () =
    if OperatingSystem.IsMacOS() then
        Environment.SetEnvironmentVariable("TMPDIR", "/private/tmp/")

let runTests argv tests =
    usePhysicalTempRoot ()

    match testKinds tests with
    | Error detail ->
        eprintfn "%s" detail
        2
    | Ok kinds when argv = [| "--list-test-kinds" |] ->
        use output = Console.OpenStandardOutput()
        use writer = new Utf8JsonWriter(output)
        writer.WriteStartArray()

        for kind in kinds do
            writer.WriteStringValue(kind: string)

        writer.WriteEndArray()
        writer.Flush()
        output.WriteByte 10uy
        0
    | Ok _ ->
        match arguments argv with
        | Error detail ->
            eprintfn "%s" detail
            2
        | Ok(kind, remaining) ->
            let selected =
                kind
                |> Option.map (fun kind -> selectKind kind tests)
                |> Option.defaultValue tests

            if Test.toTestCodeList selected |> List.isEmpty then
                eprintfn "No tests match the selected kind."
                2
            else
                runTestsWithCLIArgs expectoDefaults remaining selected
