module Galatea.Runtime.StrictJsonTests

open System.Text.Json
open Expecto

type Entry = { name: string; note: string option }

type Settings =
    { kind: string
      count: int64 option
      entries: Entry list option
      named: Map<string, Entry> option }

type Document = { settings: Settings }

type Reply = { retained: JsonElement }

type Run = { operation: string; command: string }

type Stop = { operation: string; session: string }

type Operation =
    | Run of Run
    | Stop of Stop

type Counted =
    { revision: int64
      flag: bool
      label: string option }

let private decode text = StrictJson.decode<Document> text

let private failsWith (expected: string) text =
    match decode text with
    | Error reason -> Expect.equal reason expected text
    | Ok value -> failtestf "Expected %s, decoded %A" expected value

let tests =
    testList
        "strict JSON/unit"
        [ testCase "absent option members decode as None"
          <| fun () ->
              match decode """{"settings":{"kind":"a"}}""" with
              | Ok document ->
                  Expect.equal document.settings.kind "a" "required member"
                  Expect.isNone document.settings.count "absent option"
              | Error reason -> failtest reason
          testCase "lists and maps decode with nested records"
          <| fun () ->
              match
                  decode """{"settings":{"kind":"a","entries":[{"name":"x"}],"named":{"k":{"name":"y","note":"n"}}}}"""
              with
              | Ok document ->
                  Expect.equal document.settings.entries (Some [ { name = "x"; note = None } ]) "list"
                  Expect.equal document.settings.named.Value["k"].note (Some "n") "map value"
              | Error reason -> failtest reason
          testCase "errors name the JSON path and the reason"
          <| fun () ->
              failsWith "$.settings.extra is not a known field" """{"settings":{"kind":"a","extra":1}}"""
              failsWith "$.settings.kind is repeated" """{"settings":{"kind":"a","kind":"b"}}"""
              failsWith "$.settings.count has the wrong value type" """{"settings":{"kind":"a","count":"1"}}"""
              failsWith "$.settings.count has the wrong value type" """{"settings":{"kind":"a","count":1.5}}"""
              failsWith "$.settings.kind cannot be null" """{"settings":{"kind":null}}"""
              failsWith "$.settings.count cannot be null" """{"settings":{"kind":"a","count":null}}"""
              failsWith "$ is not valid JSON" """{"settings":"""
          testCase "missing required members are reported at any depth"
          <| fun () ->
              failsWith "$.settings is required" "{}"
              failsWith "$.settings.kind is required" """{"settings":{}}"""

              failsWith
                  "$.settings.entries[1].name is required"
                  """{"settings":{"kind":"a","entries":[{"name":"x"},{}]}}"""

              failsWith "$.settings.named.k.name is required" """{"settings":{"kind":"a","named":{"k":{}}}}"""
          testCase "missing required value members are reported"
          <| fun () ->
              Expect.equal (StrictJson.decode<Counted> """{"flag":true}""") (Error "$.revision is required") "int64"
              Expect.equal (StrictJson.decode<Counted> """{"revision":0}""") (Error "$.flag is required") "bool"

              Expect.equal
                  (StrictJson.decode<Counted> """{"revision":0,"flag":false}""")
                  (Ok
                      { revision = 0L
                        flag = false
                        label = None })
                  "present zero values decode"
          testCase "elements decode with the same rules"
          <| fun () ->
              use document = JsonDocument.Parse """{"kind":"a","count":2}"""

              Expect.equal
                  (StrictJson.decodeElement<Settings> document.RootElement |> Result.map _.count)
                  (Ok(Some 2L))
                  "element"

              use invalid = JsonDocument.Parse """{"count":2}"""

              Expect.equal
                  (StrictJson.decodeElement<Settings> invalid.RootElement)
                  (Error "$.kind is required")
                  "element path"
          testCase "tagged objects select their case decoder"
          <| fun () ->
              let decode =
                  StrictJson.decodeTagged
                      "operation"
                      [ "run", StrictJson.decodeElement<Run> >> Result.map Run
                        "stop", StrictJson.decodeElement<Stop> >> Result.map Stop ]

              Expect.equal
                  (decode """{"operation":"run","command":"ls"}""")
                  (Ok(Run { operation = "run"; command = "ls" }))
                  "run case"

              Expect.equal
                  (decode """{"operation":"stop","command":"ls"}""")
                  (Error "$.command is not a known field")
                  "fields belong to their case"

              Expect.equal (decode """{"command":"ls"}""") (Error "$.operation is required") "missing tag"

              Expect.equal
                  (decode """{"operation":"jump"}""")
                  (Error "$.operation must be one of: run, stop")
                  "unknown tag"

              Expect.equal (decode """{"operation":1}""") (Error "$.operation has the wrong value type") "tag type"
              Expect.equal (decode "[]") (Error "$ must be an object") "not an object"
              Expect.isError (decode """{"operation":"run","operation":"stop"}""") "repeated tag"
          testCase "members decode under their path and nullable members must be explicit"
          <| fun () ->
              let retained text =
                  StrictJson.decode<Reply> text
                  |> Result.bind (fun reply -> StrictJson.nullable<Entry> "$.retained" reply.retained)

              Expect.equal (retained """{"retained":null}""") (Ok None) "explicit null"
              Expect.equal (retained """{"retained":{"name":"a"}}""") (Ok(Some { name = "a"; note = None })) "value"
              Expect.equal (retained "{}") (Error "$.retained is required") "absent"
              Expect.equal (retained """{"retained":{}}""") (Error "$.retained.name is required") "nested path"

              Expect.equal
                  (retained """{"retained":{"name":"a","x":1}}""")
                  (Error "$.retained.x is not a known field")
                  "nested unknown member"

              let tolerant text =
                  StrictJson.decode<Reply> text
                  |> Result.bind (fun reply -> StrictJson.absentOrNull<Entry> "$.retained" reply.retained)

              Expect.equal (tolerant "{}") (Ok None) "absent is no value"
              Expect.equal (tolerant """{"retained":null}""") (Ok None) "null is no value"
              Expect.equal (tolerant """{"retained":{}}""") (Error "$.retained.name is required") "value is strict" ]
