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
