module Galatea.Runtime.StrictJsonTests

open System
open System.Text
open System.Text.Json
open Expecto
open Galatea.Json
open Galatea.RuntimeFixture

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
    Expect.equal (decode text) (Error expected) text

let tests =
    testList
        "strict JSON/unit"
        [ testCase "absent option members decode as None"
          <| fun () ->
              let document = decode """{"settings":{"kind":"a"}}""" |> ok
              Expect.equal document.settings.kind "a" "required member"
              Expect.isNone document.settings.count "absent option"
          testCase "lists and maps decode with nested records"
          <| fun () ->
              let document =
                  decode """{"settings":{"kind":"a","entries":[{"name":"x"}],"named":{"k":{"name":"y","note":"n"}}}}"""
                  |> ok

              Expect.equal document.settings.entries (Some [ { name = "x"; note = None } ]) "list"
              Expect.equal document.settings.named.Value["k"].note (Some "n") "map value"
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
              let decodeOp =
                  StrictJson.decodeTagged
                      "operation"
                      [ "run", StrictJson.decodeElement<Run> >> Result.map Run
                        "stop", StrictJson.decodeElement<Stop> >> Result.map Stop ]

              Expect.equal
                  (decodeOp """{"operation":"run","command":"ls"}""")
                  (Ok(Run { operation = "run"; command = "ls" }))
                  "run case"

              Expect.equal
                  (decodeOp """{"operation":"stop","command":"ls"}""")
                  (Error "$.command is not a known field")
                  "fields belong to their case"

              Expect.equal (decodeOp """{"command":"ls"}""") (Error "$.operation is required") "missing tag"

              Expect.equal
                  (decodeOp """{"operation":"jump"}""")
                  (Error "$.operation must be one of: run, stop")
                  "unknown tag"

              Expect.equal (decodeOp """{"operation":1}""") (Error "$.operation has the wrong value type") "tag type"
              Expect.equal (decodeOp "[]") (Error "$ must be an object") "not an object"
              Expect.isError (decodeOp """{"operation":"run","operation":"stop"}""") "repeated tag"
          testCase "members decode under their path"
          <| fun () ->
              let retained text =
                  StrictJson.decode<Reply> text
                  |> Result.bind (fun reply -> StrictJson.decodeMember<Entry> "$.retained" reply.retained)

              Expect.equal (retained """{"retained":{"name":"a"}}""") (Ok { name = "a"; note = None }) "value"
              Expect.equal (retained """{"retained":{}}""") (Error "$.retained.name is required") "nested path"

              Expect.equal
                  (retained """{"retained":{"name":"a","note":null}}""")
                  (Error "$.retained.note cannot be null")
                  "nested null"

              Expect.equal
                  (retained """{"retained":{"name":"a","x":1}}""")
                  (Error "$.retained.x is not a known field")
                  "nested unknown member"

              Expect.equal
                  (StrictJson.decode<Reply> """{"retained":{"a":1,"a":2}}""")
                  (Error "$.retained.a is repeated")
                  "repeated member inside raw element"
          testCase "parseObject and decodeCursor validate strict JSON"
          <| fun () ->
              Expect.equal (StrictJson.parseObject "Tool result" null) (Error "Tool result must be valid JSON") "null"

              Expect.equal
                  (StrictJson.parseObject "Tool result" "{")
                  (Error "Tool result must be valid JSON")
                  "malformed"

              Expect.equal
                  (StrictJson.parseObject "Tool result" "[]")
                  (Error "Tool result must be a JSON object")
                  "array"

              Expect.equal
                  (StrictJson.parseObject "Tool result" """{"a":1,"a":2}""")
                  (Error "Tool result must be valid JSON")
                  "duplicate key"

              Expect.isOk (StrictJson.parseObject "Tool result" """{"a":1}""") "valid object"

              let encoded =
                  Convert.ToBase64String(Encoding.UTF8.GetBytes """{"name":"page","note":"ok"}""")

              Expect.equal
                  (StrictJson.decodeCursor<Entry> 256 "Directory" encoded)
                  (Ok { name = "page"; note = Some "ok" })
                  "valid cursor"

              Expect.equal
                  (StrictJson.decodeCursor<Entry> 8 "Directory" encoded)
                  (Error "Directory cursor is too large.")
                  "cursor byte limit"

              Expect.equal
                  (StrictJson.decodeCursor<Entry> 256 "Directory" "%%%")
                  (Error "Invalid directory cursor.")
                  "invalid base64"

              let badPayload = Convert.ToBase64String(Encoding.UTF8.GetBytes """{"extra":1}""")

              Expect.equal
                  (StrictJson.decodeCursor<Entry> 256 "Directory" badPayload)
                  (Error "Invalid directory cursor.")
                  "invalid cursor payload" ]
