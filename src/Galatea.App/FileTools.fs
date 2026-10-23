namespace Galatea.App

open System
open System.IO
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime

/// How model file tools reach the workspace. A configured root is a fixed ceiling.
/// Without one, each Session's persisted scopes grant paths; the host's working
/// directory never does.
[<RequireQualifiedAccess>]
type internal WorkspaceAccess =
    | Disabled
    | Root of LocalAuthority
    | SessionScopes

/// File authority for model tools: workspace access, the paths it always excludes, and notes.
type internal FileAuthority =
    { workspace: WorkspaceAccess
      excluded: string list
      notes: LocalAuthority }

module internal FileTools =

    let limits =
        LocalFileLimits.tryCreate 4096L 262_144L 10_000 16_777_216L 2048 128 512L 32 128 4_194_304L
        |> Failures.require

    /// The authority that owns a path for a Session: the configured root, notes when
    /// included, or the longest of the Session's own existing scopes.
    let authorityFor (access: FileAuthority) includeNotes (binding: SessionBinding) (path: string) =
        let fixedAuthority =
            [ match access.workspace with
              | WorkspaceAccess.Root root -> yield root
              | _ -> ()
              if includeNotes then
                  yield access.notes ]
            |> List.sortByDescending (LocalAuthority.root >> String.length)
            |> List.tryFind (fun authority -> LocalFilePath.within (LocalAuthority.root authority) path)

        match fixedAuthority, access.workspace with
        | Some authority, _ -> Some authority
        | None, WorkspaceAccess.SessionScopes ->
            let rec existingDirectory path =
                if Directory.Exists path then
                    Some path
                else
                    Path.GetDirectoryName path |> Option.ofObj |> Option.bind existingDirectory

            binding.readScope @ binding.writeScope
            |> List.filter Path.IsPathFullyQualified
            |> List.sortByDescending String.length
            |> List.tryPick (fun scope ->
                if LocalFilePath.within scope path then
                    existingDirectory scope
                    |> Option.bind (fun root -> LocalAuthority.tryCreate root access.excluded |> Result.toOption)
                else
                    None)
        | None, _ -> None

    /// A stable description of the authority for adapter fingerprints.
    let identity (access: FileAuthority) =
        let authority value =
            Canonical.encodeFields (LocalAuthority.root value :: LocalAuthority.excluded value)

        Canonical.encodeFields
            [ match access.workspace with
              | WorkspaceAccess.Disabled -> "disabled"
              | WorkspaceAccess.Root root -> "root:" + authority root
              | WorkspaceAccess.SessionScopes -> "session-scopes"
              Canonical.encodeFields access.excluded
              authority access.notes ]

    /// Whether the binding can write workspace files, apart from notes.
    let workspaceWritable (access: FileAuthority) (binding: SessionBinding) =
        binding.writeScope
        |> List.exists (fun path ->
            if LocalFilePath.within (LocalAuthority.root access.notes) path then
                false
            else
                authorityFor access false binding path
                |> Option.exists (fun authority ->
                    LocalFilePath.resolve limits authority (LocalAuthority.root authority) path
                    |> Result.isOk))

    // Bounded shared locks cover the entire read/precondition/write operation.
    let private locks = Array.init 257 (fun _ -> obj ())

    let private withPaths paths action =
        let indexes =
            paths
            |> List.map (fun (path: string) ->
                let hash =
                    if OperatingSystem.IsWindows() then
                        StringComparer.OrdinalIgnoreCase.GetHashCode path
                    else
                        StringComparer.Ordinal.GetHashCode path

                int (uint32 hash % uint32 locks.Length))
            |> List.distinct
            |> List.sort

        let rec acquire =
            function
            | [] -> action ()
            | index :: rest -> lock locks[index] (fun () -> acquire rest)

        acquire indexes

    let private fields allowed (root: JsonElement) =
        if root.ValueKind <> JsonValueKind.Object then
            invalidOp "Tool arguments must be an object."

        for field in root.EnumerateObject() do
            if not (List.contains field.Name allowed) then
                invalidOp ("Unknown argument: " + field.Name)

    let private optional (name: string) (root: JsonElement) =
        match root.TryGetProperty name with
        | true, value when value.ValueKind <> JsonValueKind.Null -> Some value
        | _ -> None

    let private text name root =
        optional name root
        |> Option.map (fun value -> value.GetString() |> Option.ofObj |> Option.defaultValue "")

    let private required name root =
        text name root
        |> Option.defaultWith (fun () -> invalidOp ("Missing argument: " + name))

    let private number name fallback root =
        optional name root |> Option.map _.GetInt64() |> Option.defaultValue fallback

    let private args call =
        MachineJson.parseObject "tool arguments" (ExactText.value call.arguments)
        |> Failures.require

    let create contentLimits (store: Store) (access: FileAuthority) =
        let body text =
            Content.text contentLimits text |> Failures.require

        let problem text = Problem.create (body text)
        let json value = body (JsonSerializer.Serialize value)

        let returned value =
            CallOutcome.Returned(ToolOutput.Content(Some(json value)))

        let bound (context: AttemptContext) writing requested =
            let requested =
                LocalFilePath.normalized limits context.binding.workingDirectory requested
                |> Option.defaultWith (fun () -> invalidOp "Invalid file path.")

            let current =
                store.Session context.session
                |> Failures.require
                |> Option.defaultWith (fun () -> invalidOp "Session is unavailable.")

            let authority =
                authorityFor access true context.binding requested
                |> Option.defaultWith (fun () -> invalidOp "Path is outside local file authority.")

            let path =
                (if writing then
                     LocalFilePatch.resolveWritable
                 else
                     LocalFilePath.resolve)
                    limits
                    authority
                    (LocalAuthority.root authority)
                    requested
                |> Failures.require

            let scopes (binding: SessionBinding) =
                if writing then binding.writeScope else binding.readScope

            let grants binding =
                scopes binding |> List.exists (fun root -> LocalFilePath.within root path)

            if not (grants context.binding && grants current.binding) then
                invalidOp "Path is outside the Session's current or admitted scope."

            authority, path

        let observed rangeStart fileLength mediaType (bytes: byte[]) =
            let digest = ContentDigest.compute bytes

            let text =
                try
                    Some(Utf8.decode bytes)
                with :? Text.DecoderFallbackException ->
                    None

            let retained =
                store.RetainContent(contentLimits.maxReferencedBytes, mediaType, None, bytes)

            let preview = text |> Option.map (ContentPreview.text 8192L)

            let metadata =
                json
                    {| digest = ContentDigest.toText digest
                       byte_length = bytes.LongLength
                       media_type = mediaType
                       offset = rangeStart
                       end_offset = rangeStart + bytes.LongLength
                       file_byte_length = fileLength
                       text = preview
                       text_truncated = text |> Option.exists (fun value -> int64 (Utf8.byteCount value) > 8192L)
                       available = Result.isOk retained
                       problem =
                        match retained with
                        | Ok _ -> None
                        | Error _ -> Some "The read returned, but its content could not be retained." |}

            let reference =
                match retained with
                | Ok reference -> reference
                | Error _ -> store.CaptureContent(contentLimits, mediaType, bytes)

            let part =
                if
                    rangeStart = 0L
                    && bytes.LongLength = fileLength
                    && mediaType.StartsWith("image/", StringComparison.Ordinal)
                    && Result.isOk retained
                then
                    ContentPart.Media reference
                else
                    ContentPart.Reference reference

            AgentContent.tryCreate contentLimits (AgentContent.parts metadata @ [ part ])
            |> Failures.require
            |> Some
            |> ToolOutput.Content
            |> CallOutcome.Returned

        let adapter name description schema policy execute =
            let declaration = ToolContracts.declaration name description schema

            let identity =
                [ "files"; declaration.contractKey; identity access ]
                |> Canonical.encodeFields
                |> Utf8.encode
                |> ContentDigest.compute
                |> ContentDigest.toText

            { declaration = declaration
              isAvailable = fun session -> name <> "apply_patch" || ToolAdapter.writable session.binding
              bind = ToolAdapter.binding (identity) policy ((fun _ _ -> Ok None))
              reconcile = None
              execute =
                fun context call cancellation ->
                    task {
                        cancellation.ThrowIfCancellationRequested()
                        let mutable effectStarted = false

                        try
                            return execute context (args call) (fun () -> effectStarted <- true) cancellation
                        with
                        | :? OperationCanceledException -> return raise (OperationCanceledException(cancellation))
                        | :? StoreFailure as failure -> return raise failure
                        | failure when effectStarted -> return CallOutcome.Indeterminate(problem failure.Message)
                        | failure -> return CallOutcome.Refused(problem failure.Message)
                    } }

        let openTool =
            adapter
                "open"
                "Read a byte range of a retained content digest or an authorized file. A digest identifies only the returned range; read the whole file before using its digest in apply_patch. Continue at end_offset; large text includes a preview and a retained content digest."
                """{"type":"object","properties":{"path":{"type":"string"},"digest":{"type":"string"},"offset":{"type":"integer","minimum":0},"max_bytes":{"type":"integer","minimum":1,"maximum":262144}},"additionalProperties":false}"""
                ReplayPolicy.Repeatable
                (fun context root _ _ ->
                    fields [ "path"; "digest"; "offset"; "max_bytes" ] root
                    let offset = number "offset" 0L root
                    let count = number "max_bytes" 16_384L root

                    if count < 1L || count > int64 (LocalFileLimits.maximumOpenBytes limits) then
                        invalidOp "max_bytes is outside the read limit."

                    match text "path" root, text "digest" root with
                    | Some requested, None ->
                        let authority, path = bound context false requested

                        let value =
                            LocalFileOpen.openPath
                                limits
                                authority
                                (LocalAuthority.root authority)
                                { path = path
                                  offset = offset
                                  maximumBytes = Some(int count) }
                            |> Failures.require

                        observed
                            offset
                            (LocalOpen.fileByteLength value)
                            (LocalOpen.mediaType value)
                            (LocalOpen.bytes value)
                    | None, Some digest ->
                        let parsedDigest = ContentDigest.tryParse digest |> Failures.require

                        if not (store.CanReadContent(context.session, parsedDigest) |> Failures.require) then
                            invalidOp "Content is not part of this Session's retained evidence."

                        let reference =
                            store.ContentReference(ContentDigest.tryParse digest |> Failures.require)
                            |> Failures.require
                            |> Option.defaultWith (fun () -> invalidOp "Content is unavailable.")

                        let bytes =
                            store.ReadContent(reference, offset, int count, LocalFileLimits.maximumOpenBytes limits)
                            |> Failures.require

                        observed
                            offset
                            (ExactContentRef.byteLength reference)
                            (ExactContentRef.mediaType reference)
                            bytes
                    | _ -> invalidOp "Specify exactly one of path or digest.")

        let searchTool =
            adapter
                "search"
                "Search authorized paths or UTF-8 text. Results use a stable snapshot cursor; restart the search if files change."
                """{"type":"object","properties":{"path":{"type":"string"},"mode":{"type":"string","enum":["paths","text"]},"query":{"type":"string"},"continuation":{"type":"string"},"page_size":{"type":"integer","minimum":1,"maximum":128}},"required":["path","mode","query"],"additionalProperties":false}"""
                ReplayPolicy.Repeatable
                (fun context root _ (cancellation: CancellationToken) ->
                    fields [ "path"; "mode"; "query"; "continuation"; "page_size" ] root
                    let path = required "path" root
                    let authority, path = bound context false path
                    let pageSize = number "page_size" 32L root

                    if pageSize < 1L || pageSize > 128L then
                        invalidOp "page_size is outside the search limit."

                    let page =
                        LocalFileSearch.search
                            limits
                            authority
                            (LocalAuthority.root authority)
                            { path = path
                              mode =
                                match required "mode" root with
                                | "paths" -> LocalSearchMode.Paths
                                | "text" -> LocalSearchMode.Text
                                | _ -> invalidOp "Unknown search mode."
                              query = required "query" root
                              continuation = text "continuation" root
                              pageSize = int pageSize }
                            cancellation
                        |> Failures.require

                    returned
                        {| hits =
                            LocalSearchPage.hits page
                            |> List.map (fun hit ->
                                {| path = LocalSearchHit.path hit
                                   kind = string (LocalSearchHit.kind hit: LocalSearchHitKind)
                                   line = LocalSearchHit.line hit
                                   byte_column = LocalSearchHit.byteColumn hit
                                   preview = LocalSearchHit.preview hit
                                   truncated = LocalSearchHit.previewTruncated hit |})
                           continuation = LocalSearchPage.continuation page
                           complete = LocalSearchPage.complete page
                           skipped =
                            {| excluded = LocalSearchPage.skippedExcluded page
                               links = LocalSearchPage.skippedLinks page
                               binary = LocalSearchPage.skippedBinary page
                               oversized = LocalSearchPage.skippedOversized page |} |})

        let patchTool =
            adapter
                "apply_patch"
                "Create, update, or delete UTF-8 files. Update and delete Failures.require expected_digest of the entire file. Update replaces one unique old_text with new_text. All paths are validated before writing; multi-file changes may report a partial outcome. Parent directories must exist."
                """{"type":"object","properties":{"changes":{"type":"array","minItems":1,"maxItems":32,"items":{"type":"object","properties":{"kind":{"type":"string","enum":["create","update","delete"]},"path":{"type":"string"},"content":{"type":"string"},"expected_digest":{"type":"string"},"old_text":{"type":"string"},"new_text":{"type":"string"}},"required":["kind","path"],"additionalProperties":false}}},"required":["changes"],"additionalProperties":false}"""
                ReplayPolicy.AtMostOnce
                (fun context root beginEffect _ ->
                    fields [ "changes" ] root
                    let changes = root.GetProperty("changes").EnumerateArray() |> Seq.toList

                    if changes.IsEmpty || changes.Length > 32 then
                        invalidOp "Expected between 1 and 32 file changes."

                    let paths =
                        changes
                        |> List.map (fun value -> bound context true (required "path" value) |> snd)

                    withPaths paths (fun () ->
                        let changes =
                            changes
                            |> List.map (fun value ->
                                let kind = required "kind" value

                                fields
                                    (match kind with
                                     | "create" -> [ "kind"; "path"; "content" ]
                                     | "delete" -> [ "kind"; "path"; "expected_digest" ]
                                     | "update" -> [ "kind"; "path"; "expected_digest"; "old_text"; "new_text" ]
                                     | _ -> invalidOp "Unknown patch kind.")
                                    value

                                let requested = required "path" value
                                let _, path = bound context true requested

                                match kind with
                                | "create" -> LocalPatchChange.Create(path, required "content" value)
                                | "delete" ->
                                    LocalPatchChange.Delete(
                                        path,
                                        required "expected_digest" value
                                        |> ContentDigest.tryParse
                                        |> Failures.require
                                    )
                                | _ ->
                                    bound context false requested |> ignore

                                    let source =
                                        BoundedIO.readDirectFile
                                            (int (LocalFileLimits.maximumPatchUtf8Bytes limits))
                                            "patch source"
                                            path
                                        |> Utf8.decode

                                    let oldText = required "old_text" value
                                    let index = source.IndexOf(oldText, StringComparison.Ordinal)

                                    if
                                        index < 0
                                        || (oldText.Length = 0 && source.Length <> 0)
                                        || (oldText.Length > 0
                                            && source.IndexOf(oldText, index + 1, StringComparison.Ordinal) >= 0)
                                    then
                                        invalidOp "old_text must match exactly one location."

                                    LocalPatchChange.Update(
                                        path,
                                        required "expected_digest" value
                                        |> ContentDigest.tryParse
                                        |> Failures.require,
                                        [ { offset = int64 (Utf8.byteCount (source.Substring(0, index)))
                                            oldText = oldText
                                            newText = required "new_text" value } ]
                                    ))

                        let report value =
                            json
                                {| confirmed = LocalPatchReport.confirmedPaths value
                                   unresolved = LocalPatchReport.unresolvedPaths value
                                   intended =
                                    LocalPatchReport.intendedDigests value
                                    |> List.map (fun (path, digest) ->
                                        {| path = path
                                           digest = digest |> Option.map ContentDigest.toText |})
                                   problem = LocalPatchReport.failure value |}

                        beginEffect ()

                        match
                            LocalFilePatch.applyPatchUsing
                                { beforeCommit = ignore }
                                limits
                                (fun path ->
                                    try
                                        Ok(bound context true path |> snd)
                                    with failure ->
                                        Error
                                            { path = Some path
                                              reason = LocalFileFailure.IoFailure failure.Message })
                                { changes = changes }
                        with
                        | LocalPatchOutcome.Applied value ->
                            CallOutcome.Returned(ToolOutput.Content(Some(report value)))
                        | LocalPatchOutcome.Refused error -> CallOutcome.Refused(problem (Failures.describe error))
                        | LocalPatchOutcome.Indeterminate value ->
                            CallOutcome.Indeterminate(Problem.create (report value))))

        [ openTool; searchTool; patchTool ]
