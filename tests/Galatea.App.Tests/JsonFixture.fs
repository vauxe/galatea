namespace Galatea.App

open System.Text.Json
open System.Text.Json.Nodes

module JsonFixture =
    let value (text: string) = TestJson.element text
    let boolean (value: bool) = TestJson.element value
    let integer (value: int64) = TestJson.element value
    let empty = TestJson.element (TestJson.objectValue [])

    let objectValue (fields: (string * JsonElement) list) =
        let result = JsonObject()

        for name, value in fields do
            result[name] <- JsonNode.Parse(value.GetRawText())

        TestJson.element result

    /// Adds the members every client request carries, unless the fixture already wrote them.
    let withRequestHead (kind: string) (extra: (string * string) list) (element: JsonElement) =
        let result = (JsonNode.Parse(element.GetRawText()) |> nonNull).AsObject()

        for name, text in [ "kind", kind; "id", "fixture" ] @ extra do
            if not (result.ContainsKey name) then
                result[name] <- JsonValue.Create text

        TestJson.element result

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
        if text "type" item = "reply" then
            text "id" item |> Some
        else
            None

    /// The Session and text of a raw `message` notification that stores a model turn.
    let assistantReply (item: JsonElement) =
        if TestJson.operation item <> "session.message" then
            None
        else
            match (TestJson.decode FrameCodec.server) item with
            | Ok(ServerFrame.Event(HostEvent.Message {
                                                         session = session
                                                         body = MessageContent.Assistant(content, _, _)
                                                     })) -> Some(session, RecordProjection.textOf content.parts)
            | _ -> None
