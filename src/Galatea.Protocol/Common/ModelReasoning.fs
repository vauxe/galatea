namespace Galatea.App.Common

open System
open System.Text
open System.Text.Json

module ModelReasoning =
    let isEffort (value: string) =
        not (String.IsNullOrWhiteSpace value)
        && not (
            String.Equals(value.Trim(), "default", StringComparison.OrdinalIgnoreCase)
            || String.Equals(value.Trim(), "auto", StringComparison.OrdinalIgnoreCase)
        )

    let sanitizeLevels (values: string seq) =
        values
        |> Seq.filter (fun value ->
            isEffort value
            && not (Seq.exists Char.IsControl value)
            && Encoding.UTF8.GetByteCount value <= 64)
        |> Seq.distinct
        |> Seq.truncate 16
        |> Seq.toList

    let chooseDefault levels preferred =
        preferred
        |> Option.filter (fun value -> List.contains value levels)
        |> Option.orElseWith (fun () -> [ "medium"; "high" ] |> List.tryFind (fun value -> List.contains value levels))
        |> Option.orElseWith (fun () -> List.tryHead levels)

    let resolve liveLevels liveDefault kind endpoint (model: string) =
        match ModelRegistry.reasoning kind endpoint model, liveLevels with
        | (ReasoningSupport.Supported(_, "default") as known), Some []
        | known, None -> known
        | known, Some raw ->
            let levels = sanitizeLevels raw

            let preferred =
                match known with
                | ReasoningSupport.Supported(_, preferred) -> liveDefault |> Option.orElse (Some preferred)
                | _ -> liveDefault

            chooseDefault levels preferred
            |> Option.map (fun level -> ReasoningSupport.Supported(levels, level))
            |> Option.defaultValue ReasoningSupport.Unsupported

type AvailableModel =
    {
        slug: string
        display_name: string
        reasoning_levels: string list option
        context_window: int64 option
        default_reasoning_level: string option
    }

module AvailableModel =
    module J = JsonCodec

    let codec: JsonCodec.Codec<AvailableModel> =
        let slugName = JsonEncodedText.Encode "slug"
        let displayName = JsonEncodedText.Encode "display_name"
        let levelsName = JsonEncodedText.Encode "reasoning_levels"
        let contextName = JsonEncodedText.Encode "context_window"
        let defaultLevelName = JsonEncodedText.Encode "default_reasoning_level"
        let levelsCodec = J.list J.string

        let write (writer: Utf8JsonWriter) (model: AvailableModel) =
            writer.WriteStartObject()
            J.writeName writer "slug" slugName
            J.encode J.string writer model.slug
            J.writeName writer "display_name" displayName
            J.encode J.string writer model.display_name

            match model.reasoning_levels with
            | Some levels ->
                J.writeName writer "reasoning_levels" levelsName
                J.encode levelsCodec writer levels
            | None -> ()

            match model.context_window with
            | Some context ->
                J.writeName writer "context_window" contextName
                J.encode J.int64 writer context
            | None -> ()

            match model.default_reasoning_level with
            | Some level ->
                J.writeName writer "default_reasoning_level" defaultLevelName
                J.encode J.string writer level
            | None -> ()

            writer.WriteEndObject()

        let read path (element: JsonElement) =
            if element.ValueKind <> JsonValueKind.Object then
                J.error path "must be an object"
            else
                let mutable slug = ValueNone
                let mutable display = ValueNone
                let mutable levels = ValueNone
                let mutable context = ValueNone
                let mutable defaultLevel = ValueNone
                let mutable firstUnknown = null
                let mutable otherUnknown = null
                let mutable failure = ValueNone
                let mutable properties = element.EnumerateObject()

                while failure.IsNone && properties.MoveNext() do
                    let property = properties.Current

                    if not (StrictJson.validPropertyName property) then
                        failure <- J.invalidPropertyName path
                    elif property.NameEquals slugName.EncodedUtf8Bytes then
                        failure <- J.storeField path "slug" property.Value &slug
                    elif property.NameEquals displayName.EncodedUtf8Bytes then
                        failure <- J.storeField path "display_name" property.Value &display
                    elif property.NameEquals levelsName.EncodedUtf8Bytes then
                        failure <- J.storeField path "reasoning_levels" property.Value &levels
                    elif property.NameEquals contextName.EncodedUtf8Bytes then
                        failure <- J.storeField path "context_window" property.Value &context
                    elif property.NameEquals defaultLevelName.EncodedUtf8Bytes then
                        failure <- J.storeField path "default_reasoning_level" property.Value &defaultLevel
                    else
                        failure <- J.storeUnknown path property &firstUnknown &otherUnknown

                match failure with
                | ValueSome detail -> Error detail
                | ValueNone ->
                    match firstUnknown with
                    | null ->
                        let defaultReasoningLevel =
                            J.readOptional path "default_reasoning_level" J.string defaultLevel &failure

                        let contextWindow = J.readOptional path "context_window" J.int64 context &failure

                        let reasoningLevels =
                            J.readOptional path "reasoning_levels" levelsCodec levels &failure

                        let displayText = J.readPresent path "display_name" J.string display &failure
                        let modelSlug = J.readPresent path "slug" J.string slug &failure
                        J.checkRequired path "slug" slug &failure
                        J.checkRequired path "display_name" display &failure

                        match failure with
                        | ValueSome detail -> Error detail
                        | ValueNone ->
                            Ok
                                {
                                    slug = modelSlug
                                    display_name = displayText
                                    reasoning_levels = reasoningLevels
                                    context_window = contextWindow
                                    default_reasoning_level = defaultReasoningLevel
                                }
                    | name -> J.fieldError path name "is not a known field"

        J.codec write read

    let bounded (project: 'a -> AvailableModel) (models: 'a seq) =
        let valid limit value =
            not (String.IsNullOrWhiteSpace value || Seq.exists Char.IsControl value)
            && Encoding.UTF8.GetByteCount value <= limit

        let mutable usedBytes = 2

        models
        |> Seq.filter (fun item ->
            let model = project item
            valid 256 model.slug && valid 512 model.display_name)
        |> Seq.distinctBy (fun item -> (project item).slug)
        |> Seq.truncate 1000
        |> Seq.takeWhile (fun item ->
            // Reserve room for the IPC envelope using the escaped model payload size.
            usedBytes <- usedBytes + 1 + (JsonCodec.encodeToBytes codec (project item)).Length
            usedBytes <= 768 * 1024)
        |> Seq.toList

    let matches (query: string) (slug: string) (name: string) =
        slug.Contains(query, StringComparison.OrdinalIgnoreCase)
        || name.Contains(query, StringComparison.OrdinalIgnoreCase)

    let reasoning (live: AvailableModel option) =
        ModelReasoning.resolve (live |> Option.bind _.reasoning_levels) (live |> Option.bind _.default_reasoning_level)
