namespace Galatea.App

open System.Text.Json
open System.Text.Json.Nodes

module JsonFixture =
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

namespace Galatea.Tui

open System.Text.Json
open Galatea.Protocol

module ClientJson =
    let field (name: string) (element: JsonElement) =
        let mutable value = Unchecked.defaultof<JsonElement>

        if element.ValueKind = JsonValueKind.Object && element.TryGetProperty(name, &value) then
            Some value
        else
            None

    let text name element =
        field name element
        |> Option.bind (fun v ->
            if v.ValueKind = JsonValueKind.String then
                Some(v.GetString() |> nonNull)
            else
                None)
        |> Option.defaultValue ""

    let number name element =
        let mutable value = 0L

        match field name element with
        | Some v when v.ValueKind = JsonValueKind.Number && v.TryGetInt64(&value) -> value
        | _ -> 0L

    let array name element =
        match field name element with
        | Some v when v.ValueKind = JsonValueKind.Array -> v.EnumerateArray() |> Seq.toList
        | _ -> []

    let notificationId (item: JsonElement) =
        let body =
            if text "kind" item = "problem" then
                item.GetProperty "problem"
            else
                item

        match field "id" body with
        | Some id -> id.GetString() |> Option.ofObj
        | None -> None

    /// The Session and text of a raw `message` notification that stores a model turn.
    let assistantReply (item: JsonElement) =
        if text "kind" item <> "message" then
            None
        else
            match HostJson.decode<Notification> item with
            | Ok(Notification.Message {
                                          session = session
                                          body = MessageContent.Assistant(content, _, _)
                                      }) -> Some(session, RecordProjection.textOf content.parts)
            | _ -> None
