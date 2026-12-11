namespace Galatea.App.Common

open System
open System.Text
open System.Text.Json
open System.Runtime.InteropServices

module StrictJson =
    let private codeUnit (raw: ReadOnlySpan<'T>) start =
        let mutable code = 0
        let mutable index = start

        while code >= 0 && index < start + 4 do
            let c = Int32.CreateTruncating raw[index]
            let digit = c - int '0'
            let letter = (c ||| 0x20) - int 'a'

            code <-
                if digit >= 0 && digit <= 9 then
                    (code <<< 4) + digit
                elif letter >= 0 && letter <= 5 then
                    (code <<< 4) + letter + 10
                else
                    -1

            index <- index + 1

        code

    let private isLowSurrogate code = code >= 0xDC00 && code <= 0xDFFF

    // JsonDocument checks JSON syntax. Unescaping property names and strings also requires paired surrogates.
    let private pairedEscapes (raw: ReadOnlySpan<'T>) (backslash: 'T) =
        let finish = raw.Length
        let mutable offset = 0
        let mutable valid = true

        while valid && offset < finish do
            let slash = raw.Slice(offset).IndexOf(backslash)

            if slash < 0 then
                offset <- finish
            else
                offset <- offset + slash + 1

                if offset = finish then
                    valid <- false
                else
                    let escape = Int32.CreateTruncating raw[offset]
                    offset <- offset + 1

                    if escape = int 'u' then
                        if finish - offset < 4 then
                            valid <- false
                        else
                            let code = codeUnit raw offset
                            offset <- offset + 4

                            if code >= 0xD800 && code <= 0xDBFF then
                                valid <-
                                    finish - offset >= 6
                                    && Int32.CreateTruncating raw[offset] = int '\\'
                                    && Int32.CreateTruncating raw[offset + 1] = int 'u'
                                    && isLowSurrogate (codeUnit raw (offset + 2))

                                if valid then
                                    offset <- offset + 6
                            else
                                valid <- code >= 0 && not (isLowSurrogate code)

        valid

    /// The text of a string element. Text with an unpaired surrogate escape is not valid text.
    let text (element: JsonElement) =
        if element.ValueKind = JsonValueKind.String then
            let raw = JsonMarshal.GetRawUtf8Value(element)

            if Unicode.Utf8.IsValid raw && pairedEscapes (raw.Slice(1, raw.Length - 2)) 0x5Cuy then
                Some(element.GetString() |> nonNull)
            else
                None
        else
            None

    let internal validPropertyName (property: JsonProperty) =
        let raw = JsonMarshal.GetRawUtf8PropertyName property
        Unicode.Utf8.IsValid raw && pairedEscapes raw 0x5Cuy

    let internal uniqueProperty (name: string) (root: JsonElement) =
        let mutable found = ValueNone
        let mutable repeated = false
        let mutable properties = root.EnumerateObject()

        while not repeated && properties.MoveNext() do
            let property = properties.Current

            if validPropertyName property && property.NameEquals name then
                if found.IsSome then
                    repeated <- true
                else
                    found <- ValueSome property.Value

        if repeated then
            Error("$." + name + " is repeated")
        else
            Ok found

    let internal tryProperty name (root: JsonElement) =
        if root.ValueKind = JsonValueKind.Object then
            match uniqueProperty name root with
            | Ok(ValueSome value) -> Some value
            | _ -> None
        else
            None

    let internal tryTextProperty name root =
        tryProperty name root |> Option.bind text

    let internal trySingle (element: JsonElement) =
        if element.ValueKind = JsonValueKind.Number then
            match element.TryGetSingle() with
            | true, value -> Some value
            | false, _ -> None
        else
            None

    let internal tryInt32 (element: JsonElement) =
        if element.ValueKind = JsonValueKind.Number then
            match element.TryGetInt32() with
            | true, value -> Some value
            | false, _ -> None
        else
            None

    let internal withParsedObject kind (raw: string) consume =
        let parsed =
            if not (pairedEscapes (raw.AsSpan()) '\\') then
                Error(kind + " must be valid JSON")
            else
                try
                    Ok(JsonDocument.Parse(raw, JsonDocumentOptions(AllowDuplicateProperties = false, MaxDepth = 64)))
                with
                | :? JsonException
                | :? ArgumentException -> Error(kind + " must be valid JSON")

        parsed
        |> Result.bind (fun document ->
            use document = document
            let root = document.RootElement

            if root.ValueKind = JsonValueKind.Object then
                Ok(consume root)
            else
                Error(kind + " must be a JSON object"))

    /// Parse an external object whose elements must outlive the parse.
    let parseObject kind (raw: string | null) =
        match raw with
        | null -> Error(kind + " must be valid JSON")
        | raw -> withParsedObject kind raw _.Clone()
