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

// Wall-clock time — stamps memory createdAt and due wake times.
module SystemClock =
    let create () : Clock =
        { now = fun () -> Instant(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) }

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

    let private hashOf (encoded: byte[]) = Format.hex encoded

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

                        if read <> wanted then
                            same <- false
                        else
                            let mutable i = 0

                            while same && i < read do
                                if buffer.[i] <> bytes.[offset + i] then
                                    same <- false

                                i <- i + 1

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
                if not (Format.isBlobHash hash) then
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
    let idInvalidCharPattern = "[^A-Za-z0-9_-]"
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

    // Serialize an item to markdown: a scalar frontmatter block (+ optional images:) + the text as the body.
    let toMarkdown (it: MemoryItem) : string =
        let (MemoryId id) = it.id
        let (Instant c) = it.createdAt
        let images = imagesOf it.content

        String.concat
            "\n"
            ([ "---"; "id: " + id; "createdAt: " + c.ToString CultureInfo.InvariantCulture ]
             @ (if it.pinned then [ "pinned: true" ] else [])
             @ (if List.isEmpty images then
                    []
                else
                    [ "images: "
                      + (images
                         |> List.map (fun b -> sprintf "%s %s %d" b.hash b.mediaType b.byteLength)
                         |> String.concat ", ") ])
             @ [ "---"; bodyOf it.content ])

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
          createdAt = Instant(parseLong (get "createdAt"))
          pinned = id = profileId || get "pinned" = "true" }

    // A content-addressed id: identical content → identical id, so an at-least-once redrive of the same Remember is
    // an idempotent no-op (the ledger still keeps every occurrence). 16 hex = 64 bits, ample at the expected scale.
    let private idOf (content: ContentPart list) : MemoryId =
        let material =
            bodyOf content
            + "\n"
            + (imagesOf content
               |> List.map (fun b -> sprintf "%s %s %d" b.hash b.mediaType b.byteLength)
               |> String.concat ",")

        MemoryId((Format.hex (Text.Encoding.UTF8.GetBytes material)).Substring(0, 16))

    let private fileOf (dir: string) id =
        Path.Combine(memDir dir, requireId id + ".md")

    let private readItem (path: string) =
        try
            Some(ofMarkdown (File.ReadAllText path))
        with _ ->
            None

    let private writeDurable (path: string) (text: string) =
        let directory = Path.GetDirectoryName path

        if String.IsNullOrEmpty directory then
            invalidArg "path" "a memory path must have a directory"

        Directory.CreateDirectory directory |> ignore

        let temp =
            Path.Combine(directory, "." + Path.GetFileName path + "." + Guid.NewGuid().ToString "N" + ".tmp")

        try
            let writeTemp () =
                use fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)
                let bytes = Text.Encoding.UTF8.GetBytes text
                fs.Write(bytes, 0, bytes.Length)
                fs.Flush true

            writeTemp ()
            AtomicFile.replace temp path // the old projection remains intact until the new one is durable
        with error ->
            if File.Exists temp then
                try
                    File.Delete temp
                with _ ->
                    ()

            raise error

    // Strict JSON-object field readers for current memory edits.
    // Bare strings are not memory-edit schema; they stay a convention for other inward tools that explicitly use it.
    let private jsonObjectStringOpt (name: string) (raw: string) : string option =
        try
            use d = System.Text.Json.JsonDocument.Parse raw

            if d.RootElement.ValueKind <> Text.Json.JsonValueKind.Object then
                None
            else
                match d.RootElement.TryGetProperty name with
                | true, v when v.ValueKind = Text.Json.JsonValueKind.String -> Some(v.GetString())
                | _ -> None
        with _ ->
            None

    let private jsonObjectIdOpt (raw: string) : Result<MemoryId option, string> =
        try
            use d = System.Text.Json.JsonDocument.Parse raw

            if d.RootElement.ValueKind <> Text.Json.JsonValueKind.Object then
                Ok None
            else
                match d.RootElement.TryGetProperty "id" with
                | false, _ -> Ok None
                | true, v when v.ValueKind = Text.Json.JsonValueKind.String ->
                    parseId (v.GetString()) |> Result.map Some
                | _ -> Error validIdMessage
        with _ ->
            Ok None

    let private jsonBoolOpt (name: string) (raw: string) : bool option =
        try
            use d = System.Text.Json.JsonDocument.Parse raw

            if d.RootElement.ValueKind <> Text.Json.JsonValueKind.Object then
                None
            else
                match d.RootElement.TryGetProperty name with
                | true, v when v.ValueKind = Text.Json.JsonValueKind.True -> Some true
                | true, v when v.ValueKind = Text.Json.JsonValueKind.False -> Some false
                | _ -> None
        with _ ->
            None

    // Parse a current memory-edit tool call into its normalized edit. Only the live handler interprets model-authored
    // arguments; committed outcomes and replay consume the normalized receipt below.
    let parseEditOf (tool: string) (rawArgs: string) : Result<MemoryEdit, string> option =
        match tool with
        | "remember" ->
            match jsonObjectStringOpt "content" rawArgs with
            | None
            | Some "" -> None
            | Some c ->
                match jsonObjectIdOpt rawArgs with
                | Error reason -> Some(Error reason)
                | Ok(Some id) ->
                    Some(Ok(Upsert(Some id, Text c :: Format.imagesField rawArgs, jsonBoolOpt "pin" rawArgs)))
                | Ok None -> Some(Ok(Upsert(None, Text c :: Format.imagesField rawArgs, jsonBoolOpt "pin" rawArgs)))
        | "retire" ->
            match jsonObjectIdOpt rawArgs with
            | Ok(Some id) -> Some(Ok(Retire id))
            | Ok None -> None
            | Error reason -> Some(Error reason)
        | _ -> None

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

    let private parseBlob (hash: string) (mediaType: string) (byteLength: string) =
        match Int64.TryParse(byteLength, NumberStyles.None, CultureInfo.InvariantCulture) with
        | true, length when Format.isBlobHash hash && length > 0L ->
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
        let digest = normalized |> Text.Encoding.UTF8.GetBytes |> Format.hex
        ToolReceipt(Canonical.fields [ "galatea.memory"; "1"; digest; normalized ])

    let private editOfReceipt (ToolReceipt raw) =
        match parseCanonicalFields raw with
        | Some [ "galatea.memory"; "1"; digest; normalized ] when
            digest = (normalized |> Text.Encoding.UTF8.GetBytes |> Format.hex)
            ->
            parseCanonicalEdit normalized
        | _ -> None

    let private editOfOutcome =
        function
        | Returned returned -> returned.receipt |> Option.bind editOfReceipt
        | Refused _
        | Uncertain _ -> None

    // Materialize the curated-memory view only from the normalized receipt in a committed semantic outcome. The
    // ToolResolved event itself binds that receipt to its ToolCallId; current tool names and raw args are never replayed.
    let projectResolved (memory: CuratedMemory) committedAt (_invocation: ToolInvocation) outcome =
        task {
            match editOfOutcome outcome with
            | Some edit -> do! memory.commit committedAt edit
            | None -> ()
        }

    // The loop previews the exact same normalized receipt before committing the terminal event.
    let previewResolvedStanding (memory: CuratedMemory) standingForPinned (_invocation: ToolInvocation) outcome =
        task {
            match editOfOutcome outcome with
            | Some edit ->
                let! pinned = memory.previewPinned edit
                return Some(standingForPinned pinned)
            | None -> return None
        }

    type private FoldState =
        { current: Map<string, MemoryItem>
          profileEdited: bool }

    let private applyCommit (state: FoldState) (ts: int64) (edit: MemoryEdit) : FoldState =
        match edit with
        | Upsert(idOpt, content, pinOpt) ->
            let id = idOpt |> Option.defaultValue (idOf content)
            let (MemoryId key) = id
            let existing = Map.tryFind key state.current

            let pin =
                if id = profileId then
                    true
                else
                    pinOpt
                    |> Option.defaultValue (existing |> Option.map (fun e -> e.pinned) |> Option.defaultValue false)

            match idOpt, existing with
            | None, Some _ -> state // content-addressed duplicate → the first stamp stands (idempotent redrive)
            | _, Some e when e.content = content && e.pinned = pin -> state // identical upsert → no re-stamp
            | _ ->
                { state with
                    current =
                        Map.add
                            key
                            { id = id
                              content = content
                              createdAt = Instant ts
                              pinned = pin }
                            state.current
                    profileEdited = state.profileEdited || id = profileId }
        | Retire id ->
            let (MemoryId key) = id

            { state with
                current = Map.remove key state.current
                profileEdited = state.profileEdited || id = profileId }

    let private sortedCurrent (current: Map<string, MemoryItem>) : MemoryItem list =
        current
        |> Map.toList
        |> List.map snd
        |> List.sortBy (fun i ->
            let (Instant c) = i.createdAt in
            let (MemoryId id) = i.id in
            c, id)

    let pinnedParts (memoryItems: MemoryItem list) : ContentPart list =
        memoryItems
        |> List.filter _.pinned
        |> List.sortBy (fun item ->
            let (Instant created) = item.createdAt
            let (MemoryId id) = item.id
            created, id)
        |> List.mapi (fun index item ->
            let header =
                if item.id = profileId then
                    []
                else
                    let (MemoryId id) = item.id
                    [ Text(sprintf "[%s] " id) ]

            (if index = 0 then [] else [ Text "\n" ]) @ header @ item.content)
        |> List.concat

    let private foldEditState
        (initialProfile: MemoryItem option)
        (records: SemanticRecord list)
        : MemoryItem list * bool =
        let initial =
            { current =
                initialProfile
                |> Option.map (fun profile -> Map.ofList [ "profile", profile ])
                |> Option.defaultValue Map.empty
              profileEdited = false }

        let final =
            (initial, records)
            ||> List.fold (fun state record ->
                match record.event with
                | ToolResolved(_, outcome) ->
                    match editOfOutcome outcome with
                    | Some edit -> applyCommit state record.timestamp edit
                    | None -> state
                | _ -> state)

        sortedCurrent final.current, final.profileEdited

    // Replay the ledger's successful memory edits into the expected current memory set. A ToolCall is only intent; the commit is
    // the matching ToolResolved(Returned ...), stamped by the ledger's commit time. A content-addressed Upsert remains
    // idempotent-first; an id-carrying Upsert updates in place; Retire removes. Failed/refused calls never become current memory.
    let foldEdits (records: SemanticRecord list) : MemoryItem list = foldEditState None records |> fst

    let current (genesis: GenesisRecord) (records: SemanticRecord list) : MemoryItem list =
        let initialProfile =
            genesis.profile
            |> Option.map (fun profile ->
                { id = profileId
                  content = [ Text profile ]
                  createdAt = genesis.createdAt
                  pinned = true })

        foldEditState initialProfile records |> fst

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

    // Reconcile the memory/ projection against genesis plus the ledger-derived current set. Missing, corrupt, drifted,
    // or extra files are repaired/quarantined; they never decide the live view.
    // Returns
    // (repaired ids, unreconciled filenames): unreconciled = a memory/*.md file that is not current,
    // preserved under memory/unreconciled/ — the caller surfaces it loudly, never letting it remain silently current.
    // The caller runs this unconditionally at boot; it only WRITES on a discrepancy, so a clean boot repairs nothing.
    // It replays from genesis each boot — bounding that read with a memory snapshot/watermark is a future refinement.
    let reconcile (dir: string) (genesis: GenesisRecord) (records: SemanticRecord list) : string list * string list =
        let expectedHeads = current genesis records

        let expectedFiles =
            expectedHeads
            |> List.map (fun it -> Path.GetFileName(fileOf dir it.id))
            |> Set.ofList

        let agreesWith (expected: MemoryItem) (path: string) =
            match readItem path with
            | Some current ->
                current.id = expected.id
                && current.content = expected.content
                && current.createdAt = expected.createdAt
                && current.pinned = expected.pinned
            | None -> false

        let repaired =
            [ for it in expectedHeads do
                  let path = fileOf dir it.id

                  if not (agreesWith it path) then
                      writeDurable path (toMarkdown it)
                      yield let (MemoryId id) = it.id in id ]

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

        repaired, unreconciled

    // Projection diagnostic used by persistence tests and operators. Runtime furnishing uses CuratedMemory.readAll over the
    // ledger-derived live view. A corrupt projected profile surfaces a marker rather than fabricated emptiness.
    let readPinned (dir: string) : ContentPart list =
        let d = memDir dir

        if not (Directory.Exists d) then
            []
        else
            Directory.GetFiles(d, "*.md")
            |> Array.choose (fun f ->
                try
                    let it = ofMarkdown (File.ReadAllText f)
                    if it.pinned then Some it else None
                with _ ->
                    if Path.GetFileName f = "profile.md" then
                        Some
                            { id = profileId
                              content =
                                [ Text
                                      "[profile file unreadable — possible corruption; recall scope:history to recover its edits]" ]
                              createdAt = Instant 0L
                              pinned = true }
                    else
                        None)
            |> Array.toList
            |> pinnedParts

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

                            let state =
                                { current = current
                                  profileEdited = false }

                            let next = (applyCommit state committedAt edit).current

                            if next <> current then
                                // The semantic terminal event is already authoritative when this derived commit runs.
                                // Advance the live view before repairing its human-readable projection so a projection
                                // failure can surface without making live memory contradict committed history.
                                current <- next

                                match edit, id with
                                | Upsert _, Some memoryId ->
                                    let (MemoryId key) = memoryId
                                    writeDurable (fileOf dir memoryId) (toMarkdown next.[key])
                                | Retire memoryId, _ -> File.Delete(fileOf dir memoryId)
                                | _ -> invalidOp "memory edit did not resolve an id"

                            ())
                }
          readAll = fun () -> lock gate (fun () -> current |> sortedCurrent |> Task.FromResult)
          previewPinned =
            fun edit ->
                lock gate (fun () ->
                    let state =
                        { current = current
                          profileEdited = false }

                    let (Instant timestamp) = clock.now ()

                    (applyCommit state timestamp edit).current
                    |> sortedCurrent
                    |> pinnedParts
                    |> Task.FromResult) }

    let create (dir: string) (clock: Clock) : CuratedMemory = createCurrent dir clock []

// The wakes table is a rebuildable projection. A successful wake call carries only a versioned, opaque semantic
// receipt; the table advances after ToolResolved commits and is reconstructed from that ledger after a crash.
module FileWake =

    [<Literal>]
    let private receiptPrefix = "galatea.wake/v1:"

    let receipt (Instant milliseconds) : ToolReceipt =
        ToolReceipt(receiptPrefix + milliseconds.ToString(CultureInfo.InvariantCulture))

    let private instantOfReceipt (ToolReceipt raw) =
        if isNull raw || not (raw.StartsWith(receiptPrefix, StringComparison.Ordinal)) then
            None
        else
            match
                Int64.TryParse(
                    raw.Substring(receiptPrefix.Length),
                    NumberStyles.AllowLeadingSign,
                    CultureInfo.InvariantCulture
                )
            with
            | true, milliseconds -> Some(Instant milliseconds)
            | _ -> None

    let private instantOfOutcome =
        function
        | Returned returned -> returned.receipt |> Option.bind instantOfReceipt
        | Refused _
        | Uncertain _ -> None

    let current (records: SemanticRecord list) : Instant list =
        ((Set.empty, records)
         ||> List.fold (fun armed record ->
             match record.event with
             | ToolResolved(_, outcome) ->
                 match instantOfOutcome outcome with
                 | Some instant -> Set.add instant armed
                 | None -> armed
             | event ->
                 match WakeInput.tryInstant event with
                 | Some instant -> Set.remove instant armed
                 | None -> armed))
        |> Set.toList

    let projectResolved (dir: string) (_committedAt: int64) (_invocation: ToolInvocation) outcome =
        task {
            match instantOfOutcome outcome with
            | Some instant -> Store.armWake dir instant
            | None -> ()
        }

    let reconcile (dir: string) (records: SemanticRecord list) =
        let expected = current records

        if Store.readWakes dir = expected then
            false
        else
            Store.replaceWakes dir expected
            true
