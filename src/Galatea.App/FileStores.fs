namespace Galatea.App

open System
open System.IO
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime

// Wall-clock time — stamps memory createdAt and due wake times.
module SystemClock =
    let create () : Clock =
        { now = fun () -> Instant(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) }

// Compute pacing: a minimum interval (ms) between CallModel dispatches — slows scheduled wake model calls, never forbids
// it (and never bounds the NUMBER of steps, only their rate, so an arbitrarily long task still runs). 0 = off.
module Pace =
    let minInterval (clock: Clock) (ms: int64) : unit -> Task<unit> =
        if ms <= 0L then
            fun () -> Task.FromResult()
        else
            let last = ref 0L
            fun () ->
                task {
                    let (Instant now) = clock.now ()
                    let wait = last.Value + ms - now
                    if wait > 0L then do! Task.Delay(int (min wait (int64 Int32.MaxValue)))
                    let (Instant t) = clock.now ()
                    last.Value <- t
                }

// Content-addressed blob store for input media: bytes named by their SHA-256 under blobs/; only the small
// BlobRef enters the ledger / State. Content-addressing gives free dedup and idempotent writes. Durable (fsync)
// before the referencing event is journaled, so replay never points at absent bytes.
module FileBlobStore =

    let private blobDir (dir: string) = Path.Combine(dir, "blobs")

    let private hashOf (bytes: byte[]) = Format.hex bytes

    let create (dir: string) : BlobStore =
        Directory.CreateDirectory(blobDir dir) |> ignore
        { put =
            fun mediaType bytes ->
                task {
                    let hash = hashOf bytes
                    let path = Path.Combine(blobDir dir, hash)
                    if not (File.Exists path) then // identical bytes already on disk → keep it (idempotent)
                        use fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None)
                        fs.Write(bytes, 0, bytes.Length)
                        fs.Flush true // durable before the referencing Input is committed
                    return { hash = hash; mediaType = mediaType }
                }
          get =
            fun hash ->
                if not (Format.isBlobHash hash) then
                    Task.FromResult None
                else
                    let path = Path.Combine(blobDir dir, hash)
                    Task.FromResult(if File.Exists path then Some(File.ReadAllBytes path) else None) }

// File-backed Memory: one human-legible markdown file per item under memory/. Lossless — the runtime NEVER evicts;
// Retire removes the active item; the ledger keeps the history. readAll provides full memory visibility, and the
// model reaches memory deterministically through the recall built-in.
module FileMemory =

    let private memDir (dir: string) = Path.Combine(dir, "memory")

    // The reserved, well-known name of the profile — one entry, furnished unconditionally BY THIS NAME (never
    // a scope tag, never a relevance guess). The writer and reader both go through this id so they always agree.
    let profileId = MemoryId "profile"

    let private parseLong s = match Int64.TryParse(s: string) with | true, v -> v | _ -> 0L

    let private bodyOf (parts: Part list) = parts |> List.choose (function Text t -> Some t | _ -> None) |> String.concat "\n"
    let private imagesOf (parts: Part list) = parts |> List.choose (function Image b -> Some b | _ -> None)

    // Serialize an item to markdown: a scalar frontmatter block (+ optional images:) + the text as the body.
    let toMarkdown (it: MemoryItem) : string =
        let (MemoryId id) = it.id
        let (Instant c) = it.createdAt
        let images = imagesOf it.content
        String.concat "\n"
            ([ "---"
               "id: " + id
               "createdAt: " + string c ]
             @ (if List.isEmpty images then []
                else [ "images: " + (images |> List.map (fun b -> b.hash + " " + b.mediaType) |> String.concat ", ") ])
             @ [ "---"; bodyOf it.content ])

    // Parse a markdown item back. Frontmatter is between the first two --- fences; the body (which may itself
    // contain ---) is everything after the closing fence, so content is never mangled.
    let ofMarkdown (text: string) : MemoryItem =
        // Split on '\n' WITHOUT normalizing CRLF: any trailing '\r' stays on the line, so a body authored with \r\n
        // round-trips VERBATIM (lossless, and Revise's identical-content no-op holds). Frontmatter values are .Trim()'d
        // below, and the fence match is CR-tolerant, so this only preserves the body — never mangles parsing.
        let lines = text.Split('\n')
        let close = 1 + (lines.[1..] |> Array.findIndex (fun l -> l = "---" || l = "---\r")) // index of the closing fence
        let front =
            lines.[1 .. close - 1]
            |> Array.choose (fun l ->
                match l.IndexOf ':' with
                | i when i > 0 -> Some(l.Substring(0, i).Trim(), l.Substring(i + 1).Trim())
                | _ -> None)
            |> Map.ofArray
        let get k = Map.tryFind k front |> Option.defaultValue ""
        let body = lines.[close + 1 ..] |> String.concat "\n"
        let images =
            match Map.tryFind "images" front with
            | Some s when s <> "" ->
                s.Split(',')
                |> Array.toList
                |> List.choose (fun part ->
                    match part.Trim().Split(' ') with
                    | [| h; mt |] when h <> "" -> Some(Image { hash = h; mediaType = mt })
                    | _ -> None)
            | _ -> []
        { id = MemoryId(get "id")
          content = (if body = "" then [] else [ Text body ]) @ images
          createdAt = Instant(parseLong (get "createdAt")) }

    // A content-addressed id: identical content → identical id, so an at-least-once redrive of the same Remember is
    // an idempotent no-op (the ledger still keeps every occurrence). 16 hex = 64 bits, ample at the expected scale.
    let private idOf (content: Part list) : MemoryId =
        let material = bodyOf content + "\n" + (imagesOf content |> List.map (fun b -> b.hash + " " + b.mediaType) |> String.concat ",")
        MemoryId((Format.hex (Text.Encoding.UTF8.GetBytes material)).Substring(0, 16))

    let private safe (id: string) = id.Replace(Path.DirectorySeparatorChar, '_').Replace(':', '_')
    let private fileOf (dir: string) (MemoryId id) = Path.Combine(memDir dir, safe id + ".md")

    let private readItem (path: string) =
        try Some(ofMarkdown (File.ReadAllText path))
        with _ -> None

    // All stored items, oldest first. A single unreadable file is skipped — one corrupt memory must not hide
    // the rest.
    let private items (dir: string) : MemoryItem list =
        let d = memDir dir
        if not (Directory.Exists d) then
            []
        else
            Directory.GetFiles(d, "*.md")
            |> Array.choose (fun f ->
                try Some(ofMarkdown (File.ReadAllText f))
                with ex ->
                    eprintfn "galatea: skipping unreadable memory %s (%s)" (Path.GetFileName f) ex.Message
                    None)
            |> Array.sortBy (fun i -> let (Instant c) = i.createdAt in let (MemoryId id) = i.id in (c, id)) // tiebreak by (content-addressed) id: deterministic order even when two memories share a millisecond (unstable sort + fs-order GetFiles)
            |> List.ofArray

    let private writeDurable (path: string) (text: string) =
        use fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None)
        let bytes = Text.Encoding.UTF8.GetBytes text
        fs.Write(bytes, 0, bytes.Length)
        fs.Flush true // a formed memory is durable before the referencing event is journaled

    // Parse a memory-edit tool call (remember / revise / retire) into a MemoryEdit — the ONE definition, shared by the
    // live tool handlers (BuiltinTools.memoryAndWakeTools) and the ledger-replay rebuild (foldEdits), so they can never drift.
    // None = not a memory edit, or empty/invalid args (the handler messages that into its "(... needs ...)" message).
    let editOf (tool: string) (rawArgs: string) : MemoryEdit option =
        match tool with
        | "remember" -> (match Format.jsonFieldOrBare "content" rawArgs with "" -> None | c -> Some(Write(Text c :: Format.imagesField rawArgs)))
        | "revise" -> (match Format.jsonFieldOrBare "content" rawArgs with "" -> None | c -> Some(Revise [ Text c ]))
        | "retire" -> (match Format.jsonFieldOrBare "id" rawArgs with "" -> None | id -> Some(Retire(MemoryId id)))
        | _ -> None

    type private FoldState =
        { current: Map<string, MemoryItem>
          pendingEdits: Map<int, MemoryEdit>  // edits whose ToolCall has folded but whose committing ToolCompleted has not, keyed by ToolCallId
          profileEdited: bool }

    let private applyCommit (state: FoldState) (ts: int64) (edit: MemoryEdit) : FoldState =
        match edit with
        | Write content ->
            let it = { id = idOf content; content = content; createdAt = Instant ts }
            let (MemoryId id) = it.id
            if Map.containsKey id state.current then state
            else { state with current = Map.add id it state.current }
        | Revise content ->
            let it = { id = profileId; content = content; createdAt = Instant ts }
            let (MemoryId id) = profileId
            { state with current = Map.add id it state.current; profileEdited = true }
        | Retire id ->
            let (MemoryId key) = id
            { state with current = Map.remove key state.current; profileEdited = state.profileEdited || id = profileId }

    let private sortedCurrent (current: Map<string, MemoryItem>) : MemoryItem list =
        current
        |> Map.toList
        |> List.map snd
        |> List.sortBy (fun i -> let (Instant c) = i.createdAt in let (MemoryId id) = i.id in (c, id))

    let private foldEditState (events: (int64 * Event) list) : MemoryItem list * bool =
        let initial = { current = Map.empty; pendingEdits = Map.empty; profileEdited = false }
        let final =
            (initial, events)
            ||> List.fold (fun state (ts, ev) ->
                match ev with
                | Reply (parts, _) ->
                    let pending =
                        (state.pendingEdits, parts)
                        ||> List.fold (fun pending part ->
                            match part with
                            | ToolCall(ToolCallId id, ToolName t, Args a) ->
                                match editOf t a with
                                | Some edit -> Map.add id edit pending
                                | None -> pending
                            | _ -> pending)
                    { state with pendingEdits = pending }
                | ToolCompleted(ToolCallId id, Returned _) ->
                    let edit = Map.tryFind id state.pendingEdits
                    let state = { state with pendingEdits = Map.remove id state.pendingEdits }
                    match edit with
                    | Some edit -> applyCommit state ts edit
                    | None -> state
                | ToolCompleted(ToolCallId id, Refused _) ->
                    { state with pendingEdits = Map.remove id state.pendingEdits }
                | _ -> state)
        sortedCurrent final.current, final.profileEdited

    // Replay the ledger's successful memory edits into the expected current memory set. A ToolCall is only intent; the commit is
    // the matching ToolCompleted(Returned ...), stamped by the ledger's commit time. Write remains content-addressed +
    // idempotent-first; Revise overwrites the profile; Retire removes. Failed/refused calls never become current memory.
    let foldEdits (events: (int64 * Event) list) : MemoryItem list =
        foldEditState events |> fst

    let private quarantineMemoryFile (dir: string) (path: string) : string =
        let qdir = Path.Combine(memDir dir, "unreconciled")
        Directory.CreateDirectory qdir |> ignore
        let name = Path.GetFileName path
        let stem = Path.GetFileNameWithoutExtension name
        let ext = Path.GetExtension name
        let rec target n =
            let candidate =
                if n = 0 then Path.Combine(qdir, name)
                else Path.Combine(qdir, sprintf "%s.%d%s" stem n ext)
            if File.Exists candidate then target (n + 1) else candidate
        File.Move(path, target 0)
        name

    // Reconcile memory/ against the ledger: the files are the current memory set, the ledger is the edit history, so a
    // missing, corrupt, or drifted ledger-backed item is repaired by replaying its edit calls, and any extra file is moved
    // out of the current set. Before the first successful profile edit, a parseable profile.md is already current.
    // Returns
    // (repaired ids, unreconciled filenames): unreconciled = a memory/*.md file that is not current,
    // preserved under memory/unreconciled/ — the caller surfaces it loudly, never letting it remain silently current.
    // The caller runs this unconditionally at boot; it only WRITES on a discrepancy, so a clean boot repairs nothing.
    // It replays from genesis each boot — bounding that read with a memory snapshot/watermark is a future refinement.
    let reconcile (dir: string) (events: (int64 * Event) list) : string list * string list =
        let expected, profileEditedInLedger = foldEditState events
        let currentProfile =
            if profileEditedInLedger then
                None
            else
                match readItem (fileOf dir profileId) with
                | Some item when item.id = profileId -> Some item
                | _ -> None
        let expectedHeads =
            match currentProfile with
            | Some profile -> expected @ [ profile ]
            | None -> expected
        let expectedFiles =
            expectedHeads
            |> List.map (fun it -> Path.GetFileName(fileOf dir it.id))
            |> Set.ofList
        let agreesWith (expected: MemoryItem) (path: string) =
            match readItem path with
            | Some current -> current.id = expected.id && current.content = expected.content && current.createdAt = expected.createdAt
            | None -> false
        let repaired =
            [ for it in expectedHeads do
                let path = fileOf dir it.id
                if not (agreesWith it path) then
                    writeDurable path (toMarkdown it)
                    yield (let (MemoryId id) = it.id in id) ]
        let unreconciled =
            let d = memDir dir
            if not (Directory.Exists d) then
                []
            else
                Directory.GetFiles(d, "*.md")
                |> Array.choose (fun f ->
                    let name = Path.GetFileName f
                    if expectedFiles.Contains name then None else Some(quarantineMemoryFile dir f))
                |> List.ofArray
        repaired, unreconciled

    // Read the profile — the reserved, named entry — as raw content parts ([] when none has been authored).
    // Used by the furnisher, which mirrors the reserved-name logic so the writer and reader stay in lockstep.
    let readProfile (dir: string) : Part list =
        let path = fileOf dir profileId
        if File.Exists path then
            // loud, not silent-empty: a present-but-corrupt profile must not read as "no profile yet" (that would be
            // fabricated emptiness — the next model call would receive the wrong profile state). Surface a notice.
            try (ofMarkdown (File.ReadAllText path)).content
            with _ -> [ Text "[profile file unreadable — possible corruption; recall scope:history to recover its edits]" ]
        else []

    // Seed the INITIAL profile from owner-provided text — written ONCE, iff none exists yet, so a later genesis
    // attempt never clobbers a profile the model authored via Revise. Goes through the same toMarkdown format the
    // reader expects, so seed and reader stay in lockstep. The model owns it thereafter (editing the seed cannot rewrite
    // it). A blank seed writes nothing; an absent or empty starting profile is honestly empty until revised.
    let seedProfile (dir: string) (clock: Clock) (text: string) : unit =
        let path = fileOf dir profileId
        if not (File.Exists path) && not (System.String.IsNullOrWhiteSpace text) then
            Directory.CreateDirectory(memDir dir) |> ignore
            let (Instant ms) = clock.now ()
            let item = { id = profileId; content = [ Text text ]; createdAt = Instant ms }
            writeDurable path (toMarkdown item)

    let create (dir: string) (clock: Clock) : Memory =
        Directory.CreateDirectory(memDir dir) |> ignore

        { remember =
            fun edit ->
                task {
                    match edit with
                    | Write content ->
                        let id = idOf content
                        let path = fileOf dir id
                        // idempotent: this exact content is already kept → a redrive is a no-op. The lossless ledger
                        // still records every occurrence; the curated set holds the fact once.
                        if File.Exists path then ()
                        else
                            let (Instant ms) = clock.now ()
                            let item = { id = id; content = content; createdAt = Instant ms }
                            writeDurable path (toMarkdown item)
                    | Revise content ->
                        // the profile: one reserved, named entry, SUPERSEDED IN PLACE. Idempotent on identical
                        // content (a redrive is a no-op); when the content changes, the entry is overwritten and its
                        // createdAt re-stamped to now. readAll surfaces it like any other item.
                        let path = fileOf dir profileId
                        // Compares the round-tripped on-disk content against the new content. The wire only ever sends
                        // non-empty content here (the model authors a profile with substance), and toMarkdown/
                        // ofMarkdown round-trips that faithfully — so the equality is exact for every reachable input.
                        let unchanged = File.Exists path && (readProfile dir = content)
                        if unchanged then ()
                        else
                            let (Instant ms) = clock.now ()
                            let item = { id = profileId; content = content; createdAt = Instant ms }
                            writeDurable path (toMarkdown item)
                    | Retire id ->
                        // Retire removes the active item. The ledger keeps the history.
                        File.Delete(fileOf dir id)
                }
          readAll = fun () -> Task.FromResult(items dir) }
