namespace Galatea.Runtime

open System
open System.Text.Json
open System.Text.Json.Serialization
open Galatea.Core

/// Persist only the data needed to reconstruct a validated domain value.
type private ValidatedConverter<'value, 'stored when 'value: not null and 'stored: not null>
    (store: 'value -> 'stored, restore: 'stored -> Result<'value, string>) =
    inherit JsonConverter<'value>()
    override _.HandleNull = true

    override _.Read(reader, _, options) : 'value =
        let stored =
            match JsonSerializer.Deserialize(&reader, typeof<'stored>, options) with
            | null -> raise (JsonException("Missing " + typeof<'value>.Name + "."))
            | value -> unbox<'stored> value

        match restore stored with
        | Ok value -> value
        | Error detail -> raise (JsonException(typeof<'value>.Name + ": " + detail))

    override _.Write(writer, value: 'value, options) =
        JsonSerializer.Serialize<'stored>(writer, store value, options)

type private StoredContentRef =
    { digest: ContentDigest
      mediaType: string
      byteLength: int64
      preview: ExactText option }

module internal Serialization =
    let options =
        let options =
            JsonSerializerOptions(UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)

        let add store restore =
            options.Converters.Add(ValidatedConverter<_, _>(store, restore))

        let identity result =
            Result.mapError (fun (error: IdentityError) -> error.Message) result

        let content result =
            Result.mapError (fun (error: ContentError) -> error.Message) result

        add SessionId.toText (SessionId.tryParse >> identity)
        add EntryId.toText (EntryId.tryParse >> identity)
        add CallId.toText (CallId.tryParse >> identity)
        add ContentDigest.toText (ContentDigest.tryParse >> content)
        add ExactText.value (ExactText.tryCreate Int64.MaxValue >> content)

        add
            (fun reference ->
                { digest = ExactContentRef.digest reference
                  mediaType = ExactContentRef.mediaType reference
                  byteLength = ExactContentRef.byteLength reference
                  preview = ExactContentRef.preview reference })
            (fun stored ->
                ExactContentRef.tryCreate stored.digest stored.mediaType stored.byteLength stored.preview
                |> content)

        add ApprovalStatus.key ApprovalStatus.ofKey
        add ApprovalMode.key ApprovalMode.ofKey

        add
            AgentContent.parts
            (AgentContent.tryCreate
                { maxParts = Int32.MaxValue
                  maxInlineUtf8Bytes = Int64.MaxValue
                  maxReferencedBytes = Int64.MaxValue
                  maxPreviewUtf8Bytes = Int64.MaxValue }
             >> content)

        options.Converters.Add(JsonFSharpConverter())
        options

    let encode value =
        JsonSerializer.SerializeToUtf8Bytes(value, options)

    /// Typed values that a view embeds in a response keep their stored member names.
    let toElement value =
        JsonSerializer.SerializeToElement(value, options)

    let decode<'a> (bytes: byte array) =
        match JsonSerializer.Deserialize(bytes, typeof<'a>, options) with
        | null -> raise (JsonException "Null stored record.")
        | value -> unbox<'a> value

    /// Cursor text is external input, not a persisted record.
    let decodeCursor<'a> name (value: string) =
        if value.Length > 2048 then
            Dispatch.reject (name + " cursor is too large.")

        let buffer = Array.zeroCreate<byte> ((value.Length * 3) / 4 + 4)
        let mutable written = 0

        if not (Convert.TryFromBase64String(value, Span buffer, &written)) then
            Dispatch.reject (name + " cursor is malformed.")

        try
            decode<'a> (buffer[0 .. written - 1])
        with :? JsonException ->
            Dispatch.reject (name + " cursor is malformed.")
