module Galatea.Runtime.MetadataPathTests

open System
open System.IO
open System.Text.RegularExpressions
open Expecto
open Microsoft.FSharp.Reflection
open Galatea.Core
open Galatea.Runtime

type private Target =
    | Entries
    | Calls
    | Observations
    | Controls

/// One JSON path that SQL names, with the Runtime file that names it.
type private Reference =
    { file: string
      target: Target
      path: string }

let private sourceRoot =
    let rec find (directory: DirectoryInfo | null) =
        match directory with
        | null -> failwith "Repository root not found."
        | directory when File.Exists(Path.Combine(directory.FullName, "galatea.slnx")) ->
            Path.Combine(directory.FullName, "src", "Galatea.Runtime")
        | directory -> find directory.Parent

    find (DirectoryInfo AppContext.BaseDirectory)

let private tableOf =
    function
    | "entries" -> Some Entries
    | "calls" -> Some Calls
    | "observations" -> Some Observations
    | _ -> None

let private reserved =
    set
        [ "WHERE"
          "JOIN"
          "LEFT"
          "ON"
          "SET"
          "UNION"
          "AS"
          "INNER"
          "ORDER"
          "LIMIT"
          "GROUP"
          "AND"
          "OR" ]

/// Table aliases declared in one SQL statement. A bare table name names itself.
let private aliasesIn (statement: string) =
    Regex.Matches(statement, @"(?:FROM|JOIN|UPDATE)\s+(entries|calls|observations)(?:\s+(?:AS\s+)?(\w+))?")
    |> Seq.collect (fun found ->
        let table = tableOf found.Groups[1].Value |> Option.get

        let alias =
            if
                found.Groups[2].Success
                && not (reserved.Contains(found.Groups[2].Value.ToUpperInvariant()))
            then
                [ found.Groups[2].Value, table ]
            else
                []

        (found.Groups[1].Value, table) :: alias)
    |> Map.ofSeq

/// Parenthesis depth before each character of a statement.
let private depths (statement: string) =
    statement
    |> Seq.scan
        (fun depth c ->
            if c = '(' then depth + 1
            elif c = ')' then depth - 1
            else depth)
        0
    |> Array.ofSeq

/// A column without an alias belongs to the updated table or to the FROM table of its own SELECT.
let private bareTable (statement: string) (position: int) =
    let depth = depths statement

    let encloses (found: Match) =
        found.Index < position
        && depth[found.Index .. position] |> Array.min >= depth[found.Index]

    let selectStart =
        Regex.Matches(statement, @"\bSELECT\b")
        |> Seq.filter encloses
        |> Seq.tryLast
        |> Option.map _.Index

    let fromTable start =
        Regex.Matches(statement.Substring start, @"\bFROM\s+(\w+)")
        |> Seq.tryFind (fun found -> depth[start + found.Index] = depth[start])
        |> Option.bind (fun found -> tableOf found.Groups[1].Value)

    let updated = Regex.Match(statement, @"UPDATE\s+(\w+)")

    if updated.Success then
        tableOf updated.Groups[1].Value
    else
        selectStart |> Option.bind fromTable

let private targetOf statement position (column: string) aliases =
    match column.Split '.' with
    | [| "metadata" |] -> bareTable statement position
    | [| alias; "metadata" |] -> Map.tryFind alias aliases
    | [| _; "controls" |]
    | [| "controls" |] -> Some Controls
    | _ -> None

let private columnPattern =
    @"json_(?:extract|set|type|remove)\(\s*((?:\w+\.)?(?:metadata|controls))\s*((?:,\s*'\$[^']*')+)"

let private pathsIn (arguments: string) =
    Regex.Matches(arguments, @"'(\$[^']*)'")
    |> Seq.map _.Groups[1].Value
    |> List.ofSeq

let private referencesIn (file: string) (text: string) =
    text.Split ';'
    |> Array.toList
    |> List.collect (fun statement ->
        let aliases = aliasesIn statement

        [ for found in Regex.Matches(statement, columnPattern) do
              match targetOf statement found.Index found.Groups[1].Value aliases with
              | Some target ->
                  for path in pathsIn found.Groups[2].Value do
                      yield
                          { file = file
                            target = target
                            path = path }
              | None -> () ])

let private runtimeReferences () =
    Directory.EnumerateFiles(sourceRoot, "*.fs", SearchOption.AllDirectories)
    |> Seq.filter (fun file -> not (file.Contains "/obj/" || file.Contains "\\obj\\"))
    |> Seq.collect (fun file -> referencesIn (Path.GetFileName file |> nonNull) (File.ReadAllText file))
    |> List.ofSeq

let private recordType target =
    match target with
    | Entries -> typeof<EntryMetadata>
    | Calls -> typeof<CallMetadata>
    | Observations -> typeof<ObservationMetadata>
    | Controls -> typeof<ControlState>

let private underlying (t: Type) =
    if t.IsGenericType && t.GetGenericTypeDefinition() = typedefof<option<_>> then
        t.GetGenericArguments()[0]
    else
        t

/// A path is declared when each segment names a field of the typed record that stores it.
let rec private declares (t: Type) segments =
    match segments with
    | [] -> true
    | segment :: rest ->
        let t = underlying t

        FSharpType.IsRecord(t, true)
        && FSharpType.GetRecordFields(t, true)
           |> Array.tryFind (fun field -> field.Name = segment)
           |> Option.exists (fun field -> declares field.PropertyType rest)

let private isDeclared target (path: string) =
    path.TrimStart('$').Split('.', StringSplitOptions.RemoveEmptyEntries)
    |> List.ofArray
    |> declares (recordType target)

let tests =
    testList
        "metadata paths/unit"
        [ testCase "SQL names only members that typed metadata records declare" (fun () ->
              let references = runtimeReferences ()
              Expect.isGreaterThan references.Length 40 "the scan finds the Runtime SQL paths"

              let undeclared =
                  references
                  |> List.filter (fun reference -> not (isDeclared reference.target reference.path))
                  |> List.map (fun reference -> $"%s{reference.file} %A{reference.target} %s{reference.path}")

              Expect.equal undeclared [] "every SQL path is a record member")

          testCase "the scan covers each metadata column and the control state" (fun () ->
              let targets = runtimeReferences () |> List.map _.target |> Set.ofList

              Expect.equal targets (set [ Entries; Calls; Observations; Controls ]) "every column is scanned")

          testCase "an undeclared member or nested member is rejected" (fun () ->
              Expect.isTrue (isDeclared Calls "$.approval.status") "declared nested member"
              Expect.isTrue (isDeclared Calls "$.tool_authority.authority.declaration.name") "declared deep member"
              Expect.isTrue (isDeclared Controls "$.cancelPosition") "declared control member"
              Expect.isFalse (isDeclared Calls "$.host_action") "removed member"
              Expect.isFalse (isDeclared Calls "$.approval.missing") "unknown nested member"
              Expect.isFalse (isDeclared Entries "$.outcome") "member of another column"
              Expect.isFalse (isDeclared Controls "$.compactRequested.more") "member of a scalar")

          testCase "the scanner reads bare columns, aliases, and removals" (fun () ->
              let sql =
                  "SELECT json_extract(c.metadata, '$.name') FROM calls c JOIN observations a ON a.id = c.id WHERE json_extract(a.metadata, '$.outcome') = 'x';"
                  + "UPDATE entries SET metadata = json_set(metadata, '$.history_count', json(@v));"
                  + "UPDATE calls SET metadata = json_remove(metadata, '$.tool_authority', '$.nope');"

              let found = referencesIn "sample" sql |> List.map (fun r -> r.target, r.path)

              Expect.equal
                  found
                  [ Calls, "$.name"
                    Observations, "$.outcome"
                    Entries, "$.history_count"
                    Calls, "$.tool_authority"
                    Calls, "$.nope" ]
                  "targets follow aliases and the updated table") ]
