namespace Galatea.App

open System
open System.Buffers.Binary
open System.Globalization
open System.IO
open System.Runtime.InteropServices
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime

// Windows scanners/indexers can briefly open a newly fsynced temp file before its atomic promotion. Retry only the
// sharing/lock violations that are known to be transient; every other IO failure keeps its original fail-fast behavior.
module internal AtomicFile =

    let private transientSharingViolation (ex: IOException) =
        let win32Code = ex.HResult &&& 0xFFFF
        OperatingSystem.IsWindows() && (win32Code = 32 || win32Code = 33)

    let private move (overwrite: bool) (source: string) (target: string) =
        let rec attempt (remaining: int) (delayMs: int) =
            try
                File.Move(source, target, overwrite)
            with :? IOException as ex when remaining > 0 && transientSharingViolation ex ->
                System.Threading.Thread.Sleep delayMs
                attempt (remaining - 1) (min 100 (delayMs * 2))

        attempt 8 10 // at most 550 ms of bounded backoff

    let create source target = move false source target
    let replace source target = move true source target

    // Publish a small text file atomically: write a dot-prefixed unique temp beside the target (directory created if
    // needed), flush it to disk, then promote it over the target — which stays intact until the new content is durable.
    // A failed publication best-effort-removes the temp; cleanup failure never masks the write/flush/publication error.
    let writeUtf8Replacing (path: string) (text: string) =
        let directory = Path.GetDirectoryName path

        if String.IsNullOrEmpty directory then
            invalidArg "path" "an atomic write target must have a directory"

        Directory.CreateDirectory directory |> ignore

        let temp =
            Path.Combine(directory, "." + Path.GetFileName path + "." + Guid.NewGuid().ToString "N" + ".tmp")

        try
            let writeTemp () =
                use stream =
                    new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)

                let bytes = Text.Encoding.UTF8.GetBytes text
                stream.Write(bytes, 0, bytes.Length)
                stream.Flush true

            writeTemp ()
            replace temp path
        with _ ->
            if File.Exists temp then
                try
                    File.Delete temp
                with _ ->
                    ()

            reraise ()

// Wall-clock time stamps memory commits and due wake times.
module SystemClock =
    let create () : Clock =
        { now = fun () -> Instant(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) }

// A derived projection may interpret a receipt only together with the exact semantic call that its ToolResolved event
// closes. The call map is transient fold state, not another authority.
module private SemanticProjection =

    let fold folder initial (records: SemanticRecord list) =
        let _, projected =
            ((Map.empty, initial), records)
            ||> List.fold (fun (pending, projected) record ->
                match record.event with
                | Reply parts ->
                    let pending' =
                        (pending, ReplyPart.calls record.sequence parts)
                        ||> List.fold (fun calls call -> Map.add call.id call calls)

                    pending', folder projected record None
                | ToolResolved(id, outcome) ->
                    match Map.tryFind id pending with
                    | Some call -> Map.remove id pending, folder projected record (Some(call, outcome))
                    | None -> pending, folder projected record None
                | Input _ -> pending, folder projected record None)

        projected

// Content-addressed blob store for input media. The address covers media type and bytes together, so a BlobRef is
// a verifiable typed capability rather than an untrusted label attached to raw bytes.
module FileBlobStore =

    [<DllImport("libc", EntryPoint = "open", SetLastError = true)>]
    extern int private openDirectory(string path, int flags)

    [<DllImport("libc", EntryPoint = "fsync", SetLastError = true)>]
    extern int private fsyncDirectory(int fd)

    [<DllImport("libc", EntryPoint = "close", SetLastError = true)>]
    extern int private closeDirectory(int fd)

    [<DllImport("kernel32.dll", EntryPoint = "MoveFileExW", CharSet = CharSet.Unicode, SetLastError = true)>]
    extern bool private moveFileDurable(string source, string target, int flags)

    [<Literal>]
    let private replaceExisting = 0x1

    [<Literal>]
    let private writeThrough = 0x8

    let private blobDir (dir: string) = Path.Combine(dir, "blobs")

    let private magic = Text.Encoding.ASCII.GetBytes "GALATEA-BLOB\000"

    let private envelope (mediaType: string) (bytes: byte[]) =
        if String.IsNullOrWhiteSpace mediaType || mediaType.Length > 1024 then
            invalidArg "mediaType" "blob media type must contain 1-1024 characters"

        let media = Text.Encoding.UTF8.GetBytes mediaType

        let encoded =
            Array.zeroCreate<byte> (magic.Length + 4 + media.Length + bytes.Length)

        Buffer.BlockCopy(magic, 0, encoded, 0, magic.Length)
        BinaryPrimitives.WriteInt32LittleEndian(encoded.AsSpan(magic.Length, 4), media.Length)
        Buffer.BlockCopy(media, 0, encoded, magic.Length + 4, media.Length)
        Buffer.BlockCopy(bytes, 0, encoded, magic.Length + 4 + media.Length, bytes.Length)
        encoded

    let private decode (encoded: byte[]) =
        if
            encoded.Length < magic.Length + 4
            || not (encoded.AsSpan(0, magic.Length).SequenceEqual magic)
        then
            raise (InvalidDataException "blob envelope is invalid")

        let mediaLength =
            BinaryPrimitives.ReadInt32LittleEndian(encoded.AsSpan(magic.Length, 4))

        let contentOffset = magic.Length + 4 + mediaLength

        if mediaLength < 1 || mediaLength > 1024 || contentOffset > encoded.Length then
            raise (InvalidDataException "blob envelope media type is invalid")

        let mediaType = Text.Encoding.UTF8.GetString(encoded, magic.Length + 4, mediaLength)
        let bytes = encoded.[contentOffset..]
        mediaType, bytes

    let private hashOf (encoded: byte[]) = Format.sha256Hex encoded

    let private sameBytes (path: string) (bytes: byte[]) =
        if not (File.Exists path) then
            false
        else
            try
                let info = FileInfo path

                if info.Length <> int64 bytes.Length then
                    false
                else
                    use fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)
                    let buffer = Array.zeroCreate<byte> 81920
                    let mutable offset = 0
                    let mutable same = true

                    while same && offset < bytes.Length do
                        let wanted = min buffer.Length (bytes.Length - offset)
                        let read = fs.Read(buffer, 0, wanted)

                        if
                            read <> wanted
                            || not (buffer.AsSpan(0, read).SequenceEqual(bytes.AsSpan(offset, read)))
                        then
                            same <- false
                        else
                            offset <- offset + read

                    same && offset = bytes.Length
            with
            | :? IOException
            | :? UnauthorizedAccessException -> false

    let private syncDirectory (dir: string) =
        if not (OperatingSystem.IsWindows()) then
            let descriptor = openDirectory (dir, 0)

            if descriptor < 0 then
                raise (ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "could not open blob directory"))

            try
                if fsyncDirectory descriptor <> 0 then
                    raise (ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "could not flush blob directory"))
            finally
                closeDirectory descriptor |> ignore

    let private promoteDurable source target =
        if OperatingSystem.IsWindows() then
            let rec attempt (remaining: int) (delayMs: int) =
                if moveFileDurable (source, target, replaceExisting ||| writeThrough) then
                    ()
                else
                    let code = Marshal.GetLastWin32Error()

                    if remaining > 0 && (code = 32 || code = 33) then
                        Threading.Thread.Sleep delayMs
                        attempt (remaining - 1) (min 100 (delayMs * 2))
                    else
                        raise (ComponentModel.Win32Exception(code, "could not promote durable blob"))

            attempt 8 10
        else
            AtomicFile.replace source target
            syncDirectory (Path.GetDirectoryName target)

    let private writeDurable (dir: string) (path: string) (bytes: byte[]) =
        let tmp =
            Path.Combine(dir, "." + Path.GetFileName path + "." + Guid.NewGuid().ToString "N" + ".tmp")

        try
            let writeTemp () =
                use fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None)
                fs.Write(bytes, 0, bytes.Length)
                fs.Flush true

            writeTemp ()
            promoteDurable tmp path
        with _ ->
            if File.Exists tmp then
                try
                    File.Delete tmp
                with _ ->
                    ()

            reraise ()

    let create (dir: string) : BlobStore =
        let blobs = blobDir dir
        Directory.CreateDirectory blobs |> ignore

        let find hash =
            task {
                if not (Format.isSha256Hex hash) then
                    return None
                else
                    let path = Path.Combine(blobs, hash)

                    if not (File.Exists path) then
                        return None
                    else
                        let encoded = File.ReadAllBytes path

                        if hashOf encoded <> hash then
                            raise (InvalidDataException "blob content does not match its address")

                        let mediaType, bytes = decode encoded

                        return
                            Some(
                                { hash = hash
                                  mediaType = mediaType
                                  byteLength = int64 bytes.Length },
                                bytes
                            )
            }

        { put =
            fun mediaType bytes ->
                task {
                    let encoded = envelope mediaType bytes
                    let hash = hashOf encoded
                    let path = Path.Combine(blobs, hash)

                    if not (sameBytes path encoded) then
                        writeDurable blobs path encoded

                    return
                        { hash = hash
                          mediaType = mediaType
                          byteLength = int64 bytes.Length }
                }
          find = find
          get =
            fun requested ->
                task {
                    match! find requested.hash with
                    | None -> return None
                    | Some(actual, bytes) when actual = requested -> return Some bytes
                    | Some _ -> return raise (InvalidDataException "blob reference does not match stored content")
                } }

// Ledger-derived curated memory with one human-legible markdown projection per item under memory/. The current view is initialized
// from genesis + semantic events and never reads projection files as authority.
module FileMemory =

    let private memDir (dir: string) = Path.Combine(dir, "memory")

    // The reserved, well-known name of the standing self-entry — pinned by invariant, furnished like any pinned
    // entry (never a scope tag, never a relevance guess). The writer and reader both go through this id so they
    // always agree.
    let profileId = MemoryId "profile"

    let idMaxLength = 80
    let idPattern = sprintf "^[A-Za-z0-9_-]{1,%d}$" idMaxLength
    let private validIdMessage = "memory id must match " + idPattern

    let private validIdChar c =
        'A' <= c && c <= 'Z'
        || 'a' <= c && c <= 'z'
        || '0' <= c && c <= '9'
        || c = '_'
        || c = '-'

    let private validIdText (id: string) =
        not (isNull id)
        && id.Length >= 1
        && id.Length <= idMaxLength
        && id |> Seq.forall validIdChar

    let private parseId (raw: string) : Result<MemoryId, string> =
        if validIdText raw then
            Ok(MemoryId raw)
        else
            Error validIdMessage

    let private requireId (MemoryId id) =
        if validIdText id then
            id
        else
            invalidArg "id" validIdMessage

    let private parseLong s =
        match Int64.TryParse(s: string) with
        | true, v -> v
        | _ -> 0L

    let private bodyOf (parts: ContentPart list) =
        parts
        |> List.choose (function
            | Text t -> Some t
            | _ -> None)
        |> String.concat "\n"

    let private imagesOf (parts: ContentPart list) =
        parts
        |> List.choose (function
            | Image b -> Some b
            | _ -> None)

    let private canonicalContent =
        function
        | Text text -> Canonical.fields [ "text"; text ]
        | Image blob ->
            Canonical.fields
                [ "image"
                  blob.hash
                  blob.mediaType
                  blob.byteLength.ToString(CultureInfo.InvariantCulture) ]
        | Referenced reference ->
            Canonical.fields
                [ "referenced"
                  reference.preview
                  reference.blob.hash
                  reference.blob.mediaType
                  reference.blob.byteLength.ToString(CultureInfo.InvariantCulture) ]

    // Serialize an item to markdown: a scalar frontmatter block (+ optional images:) + the text as the body.
    let toMarkdown (item: MemoryItem) : string =
        let (MemoryId id) = item.id
        let (Instant committedAt) = item.committedAt
        let images = imagesOf item.content

        String.concat
            "\n"
            ([ "---"
               "id: " + id
               "committedAt: " + committedAt.ToString CultureInfo.InvariantCulture ]
             @ (if item.pinned then [ "pinned: true" ] else [])
             @ (if List.isEmpty images then
                    []
                else
                    [ "images: "
                      + (images
                         |> List.map (fun b -> sprintf "%s %s %d" b.hash b.mediaType b.byteLength)
                         |> String.concat ", ") ])
             @ [ "---"; bodyOf item.content ])

    // Parse a markdown item back. Frontmatter is between the first two --- fences; the body (which may itself
    // contain ---) is everything after the closing fence, so content is never mangled.
    let ofMarkdown (text: string) : MemoryItem =
        // Split on '\n' WITHOUT normalizing CRLF: any trailing '\r' stays on the line, so a body authored with \r\n
        // round-trips VERBATIM (lossless, and the identical-content no-op holds). Frontmatter values are .Trim()'d
        // below, and the fence match is CR-tolerant, so this only preserves the body — never mangles parsing.
        let lines = text.Split '\n'
        let close = 1 + (lines.[1..] |> Array.findIndex (fun l -> l = "---" || l = "---\r")) // index of the closing fence

        let front =
            lines.[1 .. close - 1]
            |> Array.choose (fun l ->
                match l.IndexOf ':' with
                | i when i > 0 -> Some(l.Substring(0, i).Trim(), l.Substring(i + 1).Trim())
                | _ -> None)
            |> Map.ofArray

        let get k =
            Map.tryFind k front |> Option.defaultValue ""

        let body = lines.[close + 1 ..] |> String.concat "\n"

        let images =
            match Map.tryFind "images" front with
            | Some s when s <> "" ->
                s.Split ','
                |> Array.toList
                |> List.choose (fun part ->
                    match part.Trim().Split ' ' with
                    | [| h; mt; length |] when h <> "" ->
                        match Int64.TryParse length with
                        | true, byteLength when byteLength > 0L ->
                            Some(
                                Image
                                    { hash = h
                                      mediaType = mt
                                      byteLength = byteLength }
                            )
                        | _ -> None
                    | _ -> None)
            | _ -> []

        let id =
            match parseId (get "id") with
            | Ok id -> id
            | Error reason -> failwith reason

        { id = id
          content = (if body = "" then [] else [ Text body ]) @ images
          committedAt = Instant(parseLong (get "committedAt"))
          pinned = id = profileId || get "pinned" = "true" }

    // Identical content has one stable address, so at-least-once redrive is idempotent without weakening identity.
    let private idOf (content: ContentPart list) : MemoryId =
        let material = content |> List.map canonicalContent |> Canonical.fields

        MemoryId(Format.sha256Hex (Text.Encoding.UTF8.GetBytes material))

    let private validateAddress id content =
        let (MemoryId value) = id

        if Format.isSha256Hex value && id <> idOf content then
            Error "a SHA-256 memory id is an immutable content address"
        else
            Ok()

    let private fileOf (dir: string) id =
        Path.Combine(memDir dir, requireId id + ".md")

    let private readItem (path: string) =
        try
            Some(ofMarkdown (File.ReadAllText path))
        with _ ->
            None

    let private parseObject
        (tool: string)
        (allowed: Set<string>)
        (parseFields: Map<string, Text.Json.JsonElement> -> Result<MemoryEdit, string>)
        (raw: string)
        : Result<MemoryEdit, string> =
        match MachineJson.parseObject "memory edit arguments" raw with
        | Error reason -> Error reason
        | Ok root ->
            let mutable fields = Map.empty
            let mutable invalid = None

            for property in root.EnumerateObject() do
                if invalid.IsNone then
                    if not (Set.contains property.Name allowed) then
                        invalid <- Some(sprintf "%s does not accept field '%s'" tool property.Name)
                    else
                        fields <- Map.add property.Name property.Value fields

            match invalid with
            | Some reason -> Error reason
            | None -> parseFields fields

    let private requiredString
        (tool: string)
        (name: string)
        (fields: Map<string, Text.Json.JsonElement>)
        : Result<string, string> =
        match Map.tryFind name fields with
        | None -> Error(sprintf "%s requires field '%s'" tool name)
        | Some value when value.ValueKind = Text.Json.JsonValueKind.String -> Ok(value.GetString())
        | Some _ -> Error(sprintf "%s field '%s' must be a string" tool name)

    let private optionalId (fields: Map<string, Text.Json.JsonElement>) : Result<MemoryId option, string> =
        match Map.tryFind "id" fields with
        | None -> Ok None
        | Some value when value.ValueKind = Text.Json.JsonValueKind.String ->
            parseId (value.GetString()) |> Result.map Some
        | Some _ -> Error "memory field 'id' must be a string"

    let private requiredId (tool: string) (fields: Map<string, Text.Json.JsonElement>) : Result<MemoryId, string> =
        match optionalId fields with
        | Ok(Some id) -> Ok id
        | Ok None -> Error(sprintf "%s requires field 'id'" tool)
        | Error reason -> Error reason

    let private optionalPin (fields: Map<string, Text.Json.JsonElement>) : Result<bool option, string> =
        match Map.tryFind "pin" fields with
        | None -> Ok None
        | Some value when value.ValueKind = Text.Json.JsonValueKind.True -> Ok(Some true)
        | Some value when value.ValueKind = Text.Json.JsonValueKind.False -> Ok(Some false)
        | Some _ -> Error "remember field 'pin' must be a boolean"

    let private parseImageHandle (raw: string) : Result<ContentPart, string> =
        let invalid () =
            Error "every image must be a '<hash> <image media type> <positive byte length>' handle"

        if String.IsNullOrWhiteSpace raw then
            invalid ()
        else
            let text = raw.Trim()

            let unwrapped =
                if text.StartsWith("[", StringComparison.Ordinal) then
                    if text.EndsWith("]", StringComparison.Ordinal) && text.Length >= 2 then
                        Some(text.Substring(1, text.Length - 2).Trim())
                    else
                        None
                elif text.EndsWith("]", StringComparison.Ordinal) then
                    None
                else
                    Some text

            match unwrapped with
            | None -> invalid ()
            | Some value ->
                let parts = value.Split([| ' ' |], StringSplitOptions.RemoveEmptyEntries)

                let fields =
                    match parts with
                    | [| "image"; hash; mediaType; byteLength |] -> Some(hash, mediaType, byteLength)
                    | [| hash; mediaType; byteLength |] -> Some(hash, mediaType, byteLength)
                    | _ -> None

                match fields with
                | Some(hash, mediaType, rawLength) when Format.isSha256Hex hash && Format.isImageMediaType mediaType ->
                    match Int64.TryParse(rawLength, NumberStyles.None, CultureInfo.InvariantCulture) with
                    | true, byteLength when byteLength > 0L ->
                        Ok(
                            Image
                                { hash = hash
                                  mediaType = mediaType
                                  byteLength = byteLength }
                        )
                    | _ -> invalid ()
                | _ -> invalid ()

    let private optionalImages (fields: Map<string, Text.Json.JsonElement>) : Result<ContentPart list, string> =
        match Map.tryFind "images" fields with
        | None -> Ok []
        | Some value when value.ValueKind = Text.Json.JsonValueKind.Array ->
            ((Ok [], value.EnumerateArray())
             ||> Seq.fold (fun parsed element ->
                 match parsed with
                 | Error _ -> parsed
                 | Ok images when element.ValueKind = Text.Json.JsonValueKind.String ->
                     parseImageHandle (element.GetString())
                     |> Result.map (fun image -> image :: images)
                 | Ok _ -> Error "remember field 'images' must contain only image handle strings"))
            |> Result.map List.rev
        | Some _ -> Error "remember field 'images' must be an array"

    let private parseRememberFields (fields: Map<string, Text.Json.JsonElement>) : Result<MemoryEdit, string> =
        match
            requiredString "remember" "content" fields, optionalId fields, optionalPin fields, optionalImages fields
        with
        | Ok content, Ok id, Ok pin, Ok images when not (String.IsNullOrWhiteSpace content) ->
            Ok(Upsert(id, Text content :: images, pin))
        | Ok _, Ok _, Ok _, Ok _ -> Error "remember field 'content' must not be blank"
        | Error reason, _, _, _
        | _, Error reason, _, _
        | _, _, Error reason, _
        | _, _, _, Error reason -> Error reason

    let private parseRetireFields (fields: Map<string, Text.Json.JsonElement>) : Result<MemoryEdit, string> =
        requiredId "retire" fields |> Result.map Retire

    let private rememberFields = set [ "content"; "id"; "pin"; "images" ]
    let private retireFields = set [ "id" ]

    // One parser defines both execution and replay. Replay accepts a receipt only when it equals the normalized edit
    // expressed by the recorded arguments.
    let parseRemember (rawArgs: string) : Result<MemoryEdit, string> =
        parseObject "remember" rememberFields parseRememberFields rawArgs

    let parseRetire (rawArgs: string) : Result<MemoryEdit, string> =
        parseObject "retire" retireFields parseRetireFields rawArgs

    let private parseCanonicalFields (raw: string) : string list option =
        let rec loop offset fields =
            if offset = raw.Length then
                Some(List.rev fields)
            else
                let separator = raw.IndexOf(':', offset)

                if separator <= offset then
                    None
                else
                    match
                        Int32.TryParse(
                            raw.Substring(offset, separator - offset),
                            NumberStyles.None,
                            CultureInfo.InvariantCulture
                        )
                    with
                    | true, length when length >= 0 && length <= raw.Length - separator - 1 ->
                        let valueStart = separator + 1
                        loop (valueStart + length) (raw.Substring(valueStart, length) :: fields)
                    | _ -> None

        if isNull raw then None else loop 0 []

    let private parseBlob (hash: string) (mediaType: string) (byteLength: string) =
        match Int64.TryParse(byteLength, NumberStyles.None, CultureInfo.InvariantCulture) with
        | true, length when Format.isSha256Hex hash && length > 0L ->
            Some
                { hash = hash
                  mediaType = mediaType
                  byteLength = length }
        | _ -> None

    let private parseCanonicalContent raw =
        match parseCanonicalFields raw with
        | Some [ "text"; text ] -> Some(Text text)
        | Some [ "image"; hash; mediaType; byteLength ] -> parseBlob hash mediaType byteLength |> Option.map Image
        | Some [ "referenced"; preview; hash; mediaType; byteLength ] ->
            parseBlob hash mediaType byteLength
            |> Option.map (fun blob -> Referenced { blob = blob; preview = preview })
        | _ -> None

    let private parseCanonicalContentList raw =
        parseCanonicalFields raw
        |> Option.bind (fun values ->
            ((Some [], values)
             ||> List.fold (fun parsed value ->
                 match parsed, parseCanonicalContent value with
                 | Some content, Some part -> Some(part :: content)
                 | _ -> None))
            |> Option.map List.rev)

    let private parseOptional parseValue raw =
        match parseCanonicalFields raw with
        | Some [ "none" ] -> Some None
        | Some [ "some"; value ] -> parseValue value |> Option.map Some
        | _ -> None

    let private canonicalEdit =
        function
        | Upsert(id, content, pin) ->
            Canonical.fields
                [ "upsert"
                  id |> Option.map (fun (MemoryId value) -> value) |> Canonical.optional
                  content |> List.map canonicalContent |> Canonical.fields
                  pin
                  |> Option.map (fun value -> if value then "true" else "false")
                  |> Canonical.optional ]
        | Retire(MemoryId id) -> Canonical.fields [ "retire"; id ]

    let private parseCanonicalEdit raw =
        match parseCanonicalFields raw with
        | Some [ "upsert"; rawId; rawContent; rawPin ] ->
            match
                parseOptional (parseId >> Result.toOption) rawId,
                parseCanonicalContentList rawContent,
                parseOptional
                    (function
                    | "true" -> Some true
                    | "false" -> Some false
                    | _ -> None)
                    rawPin
            with
            | Some id, Some content, Some pin -> Some(Upsert(id, content, pin))
            | _ -> None
        | Some [ "retire"; rawId ] -> parseId rawId |> Result.toOption |> Option.map Retire
        | _ -> None

    let memoryReceipt (edit: MemoryEdit) : ToolReceipt =
        let normalized = canonicalEdit edit
        let digest = normalized |> Text.Encoding.UTF8.GetBytes |> Format.sha256Hex
        ToolReceipt(Canonical.fields [ "galatea.memory"; "1"; digest; normalized ])

    let private editOfReceipt (ToolReceipt raw) =
        match parseCanonicalFields raw with
        | Some [ "galatea.memory"; "1"; digest; normalized ] when
            digest = (normalized |> Text.Encoding.UTF8.GetBytes |> Format.sha256Hex)
            ->
            parseCanonicalEdit normalized
        | _ -> None

    let private editOfOutcome =
        function
        | Returned returned -> returned.receipt |> Option.bind editOfReceipt
        | Refused _
        | Uncertain _ -> None

    let private editOfResolvedCall (call: ToolCall) outcome =
        let (ToolArgs args) = call.args

        let calledEdit =
            match call.contract.name with
            | ToolName "remember" -> parseRemember args |> Result.toOption
            | ToolName "retire" -> parseRetire args |> Result.toOption
            | _ -> None

        match calledEdit, editOfOutcome outcome with
        | Some expected, Some actual when expected = actual -> Some actual
        | _ -> None

    // Materialize the curated-memory view only when the committed outcome closes a recorded memory call and its receipt
    // exactly matches that call's normalized edit.
    let projectResolved (memory: CuratedMemory) committedAt call outcome =
        task {
            match editOfResolvedCall call outcome with
            | Some edit -> do! memory.commit (Instant committedAt) edit
            | None -> ()
        }

    // The loop previews the exact same normalized receipt before committing the terminal event.
    let previewResolvedStanding (memory: CuratedMemory) call outcome =
        task {
            match editOfResolvedCall call outcome with
            | Some edit ->
                let! pinned = memory.previewPinned edit
                return Some(StandingMaterial pinned)
            | None -> return None
        }

    let private applyCommit
        (current: Map<string, MemoryItem>)
        (committedAt: Instant)
        (edit: MemoryEdit)
        : Map<string, MemoryItem> =
        match edit with
        | Upsert(idOpt, content, pinOpt) ->
            let id = idOpt |> Option.defaultValue (idOf content)
            let (MemoryId key) = id

            validateAddress id content |> Result.defaultWith (invalidArg "edit")

            let existing = Map.tryFind key current

            let pin =
                if id = profileId then
                    true
                else
                    pinOpt
                    |> Option.defaultValue (existing |> Option.map (fun e -> e.pinned) |> Option.defaultValue false)

            match existing with
            | Some item when item.content = content && item.pinned = pin -> current
            | Some item when Format.isSha256Hex key && item.content <> content ->
                invalidOp "distinct memory content cannot share one SHA-256 address"
            | _ ->
                Map.add
                    key
                    { id = id
                      content = content
                      committedAt = committedAt
                      pinned = pin }
                    current
        | Retire(MemoryId key) -> Map.remove key current

    let private sortedCurrent (current: Map<string, MemoryItem>) : MemoryItem list =
        current
        |> Map.toList
        |> List.map snd
        |> List.sortBy (fun i ->
            let (Instant committedAt) = i.committedAt in
            let (MemoryId id) = i.id in
            committedAt, id)

    let pinnedParts (memoryItems: MemoryItem list) : ContentPart list =
        memoryItems
        |> List.filter _.pinned
        |> List.sortBy (fun item ->
            let (Instant committedAt) = item.committedAt
            let (MemoryId id) = item.id
            committedAt, id)
        |> List.mapi (fun index item ->
            let header =
                if item.id = profileId then
                    []
                else
                    let (MemoryId id) = item.id
                    [ Text(sprintf "[%s] " id) ]

            (if index = 0 then [] else [ Text "\n" ]) @ header @ item.content)
        |> List.concat

    let private foldCurrent (initialProfile: MemoryItem option) (records: SemanticRecord list) : MemoryItem list =
        let initial =
            initialProfile
            |> Option.map (fun profile -> Map.ofList [ "profile", profile ])
            |> Option.defaultValue Map.empty

        records
        |> SemanticProjection.fold
            (fun current record resolved ->
                match resolved with
                | Some(call, outcome) ->
                    match editOfResolvedCall call outcome with
                    | Some edit -> applyCommit current (Instant record.timestamp) edit
                    | None -> current
                | None -> current)
            initial
        |> sortedCurrent

    // Replay the ledger's successful memory edits into the expected current memory set. A ToolCall is only intent; the commit is
    // the matching ToolResolved(Returned ...), stamped by the ledger's commit time. A content-addressed Upsert remains
    // idempotent-first; an id-carrying Upsert updates in place; Retire removes. Failed/refused calls never become current memory.
    let foldEdits (records: SemanticRecord list) : MemoryItem list = foldCurrent None records

    let current (genesis: GenesisRecord) (records: SemanticRecord list) : MemoryItem list =
        let initialProfile =
            genesis.profile
            |> Option.map (fun profile ->
                { id = profileId
                  content = [ Text profile ]
                  committedAt = genesis.createdAt
                  pinned = true })

        foldCurrent initialProfile records

    let private quarantineMemoryFile (dir: string) (path: string) : string =
        let qdir = Path.Combine(memDir dir, "unreconciled")
        Directory.CreateDirectory qdir |> ignore
        let name = Path.GetFileName path
        let stem = Path.GetFileNameWithoutExtension name
        let ext = Path.GetExtension name

        let rec target n =
            let candidate =
                if n = 0 then
                    Path.Combine(qdir, name)
                else
                    Path.Combine(qdir, sprintf "%s.%d%s" stem n ext)

            if File.Exists candidate then target (n + 1) else candidate

        File.Move(path, target 0)
        name

    type Reconciliation =
        { current: MemoryItem list
          repaired: string list
          unreconciled: string list }

    // Reconcile the memory/ projection against genesis plus the ledger-derived current set. Missing, corrupt, drifted,
    // or extra files are repaired/quarantined; they never decide the live view.
    // unreconciled = a memory/*.md file that is not current,
    // preserved under memory/unreconciled/ — the caller surfaces it loudly, never letting it remain silently current.
    // The caller runs this unconditionally at boot; it only WRITES on a discrepancy, so a clean boot repairs nothing.
    // It replays from genesis each boot — bounding that read with a memory snapshot/watermark is a future refinement.
    let reconcile (dir: string) (genesis: GenesisRecord) (records: SemanticRecord list) : Reconciliation =
        let expectedHeads = current genesis records

        let expectedFiles =
            expectedHeads
            |> List.map (fun item -> Path.GetFileName(fileOf dir item.id))
            |> Set.ofList

        let agreesWith (expected: MemoryItem) (path: string) =
            match readItem path with
            | Some current ->
                current.id = expected.id
                && current.content = expected.content
                && current.committedAt = expected.committedAt
                && current.pinned = expected.pinned
            | None -> false

        let repaired =
            [ for item in expectedHeads do
                  let path = fileOf dir item.id

                  if not (agreesWith item path) then
                      AtomicFile.writeUtf8Replacing path (toMarkdown item)
                      yield let (MemoryId id) = item.id in id ]

        let unreconciled =
            let d = memDir dir

            if not (Directory.Exists d) then
                []
            else
                Directory.GetFiles(d, "*.md")
                |> Array.choose (fun f ->
                    let name = Path.GetFileName f

                    if expectedFiles.Contains name then
                        None
                    else
                        Some(quarantineMemoryFile dir f))
                |> List.ofArray

        { current = expectedHeads
          repaired = repaired
          unreconciled = unreconciled }

    let createCurrent (dir: string) (clock: Clock) (initial: MemoryItem list) : CuratedMemory =
        Directory.CreateDirectory(memDir dir) |> ignore

        let gate = obj ()

        let mutable current =
            initial
            |> List.map (fun item -> let (MemoryId id) = item.id in id, item)
            |> Map.ofList

        { validate =
            fun edit ->
                task {
                    return
                        match edit with
                        | Upsert(Some(MemoryId id), _, _)
                        | Retire(MemoryId id) when not (validIdText id) -> Error validIdMessage
                        | Upsert(Some id, content, _) -> validateAddress id content
                        | _ -> Ok()
                }
          commit =
            fun committedAt edit ->
                task {
                    return
                        lock gate (fun () ->
                            let id =
                                match edit with
                                | Upsert(Some id, _, _)
                                | Retire id ->
                                    requireId id |> ignore
                                    Some id
                                | Upsert(None, content, _) -> Some(idOf content)

                            let next = applyCommit current committedAt edit

                            if next <> current then
                                // The semantic terminal event is already authoritative when this derived commit runs.
                                // Advance the live view before repairing its human-readable projection so a projection
                                // failure can surface without making live memory contradict committed history.
                                current <- next

                                match edit, id with
                                | Upsert _, Some memoryId ->
                                    let (MemoryId key) = memoryId
                                    // the old projection remains intact until the new one is durable
                                    AtomicFile.writeUtf8Replacing (fileOf dir memoryId) (toMarkdown next.[key])
                                | Retire memoryId, _ -> File.Delete(fileOf dir memoryId)
                                | _ -> invalidOp "memory edit did not resolve an id"

                            ())
                }
          readAll = fun () -> lock gate (fun () -> current |> sortedCurrent |> Task.FromResult)
          previewPinned =
            fun edit ->
                lock gate (fun () ->
                    applyCommit current (clock.now ()) edit
                    |> sortedCurrent
                    |> pinnedParts
                    |> Task.FromResult) }

    let create (dir: string) (clock: Clock) : CuratedMemory = createCurrent dir clock []

// The wakes table is a rebuildable projection. A resolved wake receipt binds the exact recorded arguments and absolute
// instant; the table advances after ToolResolved commits and is reconstructed from that ledger after a crash.
module FileWake =

    [<Literal>]
    let private receiptPrefix = "galatea.wake/v2:"

    let private argsDigest (ToolArgs raw) =
        raw |> Text.Encoding.UTF8.GetBytes |> Format.sha256Hex

    let receipt args (Instant milliseconds) : ToolReceipt =
        ToolReceipt(
            receiptPrefix
            + argsDigest args
            + ":"
            + milliseconds.ToString(CultureInfo.InvariantCulture)
        )

    let private instantOfReceipt (ToolReceipt raw) =
        if isNull raw || not (raw.StartsWith(receiptPrefix, StringComparison.Ordinal)) then
            None
        else
            let payload = raw.Substring(receiptPrefix.Length)
            let separator = payload.IndexOf(':')

            if separator <> 64 then
                None
            else
                match
                    Int64.TryParse(
                        payload.Substring(separator + 1),
                        NumberStyles.AllowLeadingSign,
                        CultureInfo.InvariantCulture
                    )
                with
                | true, milliseconds -> Some(payload.Substring(0, separator), Instant milliseconds)
                | _ -> None

    let private instantOfOutcome =
        function
        | Returned returned -> returned.receipt |> Option.bind instantOfReceipt
        | Refused _
        | Uncertain _ -> None

    let private instantOfResolvedCall (call: ToolCall) outcome =
        match call.contract.name, instantOfOutcome outcome with
        | ToolName "wake", Some(digest, instant) when digest = argsDigest call.args -> Some instant
        | _ -> None

    let current (records: SemanticRecord list) : Instant list =
        let armed, _ =
            records
            |> SemanticProjection.fold
                (fun (armed, consumed) record resolved ->
                    match resolved with
                    | Some(call, outcome) ->
                        match instantOfResolvedCall call outcome with
                        | Some instant when not (Set.contains instant consumed) -> Set.add instant armed, consumed
                        | Some _
                        | None -> armed, consumed
                    | None ->
                        match WakeInput.tryInstant record.event with
                        | Some instant -> Set.remove instant armed, Set.add instant consumed
                        | None -> armed, consumed)
                (Set.empty, Set.empty)

        Set.toList armed

    let projectResolved (dir: string) (_committedAt: int64) call outcome =
        task {
            match instantOfResolvedCall call outcome with
            | Some instant ->
                match Store.checkInput dir (WakeInput.create instant) with
                | Some(ExistingDuplicate _) -> ()
                | Some ExistingConflict -> invalidOp "a scheduled wake instant has conflicting input identity"
                | None -> Store.armWake dir instant
            | None -> ()
        }

    let reconcile (dir: string) (records: SemanticRecord list) =
        let expected = current records

        if Store.readWakes dir = expected then
            false
        else
            Store.replaceWakes dir expected
            true
