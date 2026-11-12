module Galatea.App.JsonFixture

open System.Text.Json
open System.Text.Json.Nodes

let value (text: string) = JsonSerializer.SerializeToElement text
let boolean (value: bool) = JsonSerializer.SerializeToElement value
let integer (value: int64) = JsonSerializer.SerializeToElement value
let empty = JsonSerializer.SerializeToElement {| |}

let objectValue (fields: (string * JsonElement) list) =
    let result = JsonObject()

    for name, value in fields do
        result[name] <- JsonNode.Parse(value.GetRawText())

    JsonSerializer.SerializeToElement result

/// Adds the members every client request carries, unless the fixture already wrote them.
let withRequestHead (kind: string) (extra: (string * string) list) (element: JsonElement) =
    let result = (JsonNode.Parse(element.GetRawText()) |> nonNull).AsObject()

    for name, text in [ "kind", kind; "id", "fixture" ] @ extra do
        if not (result.ContainsKey name) then
            result[name] <- JsonValue.Create text

    JsonSerializer.SerializeToElement result
