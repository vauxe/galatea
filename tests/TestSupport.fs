module Galatea.TestSupport

// Shared test helpers and runner configuration, linked into every test project.

open System
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto

// Blocking fixtures must leave pool workers available for the continuations they await.
let private onDedicatedThread verify =
    async {
        do!
            Task.Factory.StartNew(
                Action verify,
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default
            )
            |> Async.AwaitTask
    }

let testCaseOnDedicatedThread name verify =
    testCaseAsync name (onDedicatedThread verify)

let rec private isolateSynchronousTests =
    function
    | TestCase(Sync verify, state) -> TestCase(Async(onDedicatedThread verify), state)
    | TestCase(SyncWithCancel verify, state) ->
        TestCase(
            Async(
                async {
                    let! cancellation = Async.CancellationToken
                    do! onDedicatedThread (fun () -> verify cancellation)
                }
            ),
            state
        )
    | TestCase _ as test -> test
    | TestLabel(label, test, state) -> TestLabel(label, isolateSynchronousTests test, state)
    | TestList(tests, state) -> TestList(List.map isolateSynchronousTests tests, state)
    | Test.Sequenced(order, test) -> Test.Sequenced(order, isolateSynchronousTests test)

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
    [ Parallel
      Parallel_Workers 4
      Fail_On_Focused_Tests
      Filter ""
      No_Spinner
      Colours 0 ]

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
        printfn "%s" (JsonSerializer.Serialize(Set.toArray kinds))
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
                runTestsWithCLIArgs expectoDefaults remaining (isolateSynchronousTests selected)
