namespace Galatea.Runtime

open System
open System.IO
open System.Runtime.InteropServices
open Galatea.Core

[<RequireQualifiedAccess>]
type AgentContentStoreFailure =
    | InvalidContent of ContentError
    | LimitExceeded
    | Missing
    | ReferenceMismatch
    | Corrupt
    | Store of AgentStoreError
    | Storage of string

module AgentContentStore =

    [<DllImport("libc", EntryPoint = "open", SetLastError = true)>]
    extern int private openDirectory(string path, int flags)

    [<DllImport("libc", EntryPoint = "fsync", SetLastError = true)>]
    extern int private fsyncDirectory(int descriptor)

    [<DllImport("libc", EntryPoint = "close", SetLastError = true)>]
    extern int private closeDirectory(int descriptor)

    let private parentDirectory (path: string) =
        Path.GetDirectoryName path
        |> Option.ofObj
        |> Option.defaultWith (fun () -> invalidOp ("path has no parent directory: " + path))

    let internal contentDirectory store =
        Path.Combine(parentDirectory (AgentStore.databasePath store), "content")

    let private relativePath digest =
        Path.Combine("content", ContentDigest.toText digest)

    let internal absolutePath store digest =
        Path.Combine(parentDirectory (AgentStore.databasePath store), relativePath digest)

    let private syncDirectory path =
        if not (OperatingSystem.IsWindows()) then
            let descriptor = openDirectory (path, 0)

            if descriptor < 0 then
                raise (IOException "could not open the content directory for synchronization")

            try
                if fsyncDirectory descriptor <> 0 then
                    raise (IOException "could not synchronize the content directory")
            finally
                closeDirectory descriptor |> ignore

    let private ensureDirectory store =
        let path = contentDirectory store

        if not (Directory.Exists path) then
            Directory.CreateDirectory path |> ignore
            syncDirectory (parentDirectory path)

        path

    let private writeFile store digest (bytes: byte[]) =
        let directory = ensureDirectory store
        let target = absolutePath store digest

        if not (File.Exists target) then
            let staging =
                Path.Combine(directory, "." + ContentDigest.toText digest + "." + Guid.NewGuid().ToString("N"))

            try
                do
                    use stream =
                        new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None)

                    stream.Write(bytes, 0, bytes.Length)
                    stream.Flush true

                try
                    File.Move(staging, target, false)
                    syncDirectory directory
                with :? IOException when File.Exists target ->
                    ()
            finally
                if File.Exists staging then
                    File.Delete staging

    let private readFile maximumBytes store digest =
        let path = absolutePath store digest

        try
            use stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)

            if stream.Length > maximumBytes || stream.Length > int64 Array.MaxLength then
                Error AgentContentStoreFailure.LimitExceeded
            else
                let bytes = Array.zeroCreate<byte> (int stream.Length)
                stream.ReadExactly bytes

                match ContentDigest.compute maximumBytes bytes with
                | Ok actual when actual = digest -> Ok bytes
                | Ok _
                | Error _ -> Error AgentContentStoreFailure.Corrupt
        with
        | :? FileNotFoundException
        | :? DirectoryNotFoundException -> Error AgentContentStoreFailure.Missing
        | :? IOException as failure -> Error(AgentContentStoreFailure.Storage failure.Message)
        | :? UnauthorizedAccessException as failure -> Error(AgentContentStoreFailure.Storage failure.Message)

    let publish maximumBytes now store mediaType (bytes: byte array | null) =
        AgentStore.withContentLock store (fun () ->
            match bytes with
            | null -> Error AgentContentStoreFailure.LimitExceeded
            | bytes when maximumBytes < 0L || bytes.LongLength > maximumBytes ->
                Error AgentContentStoreFailure.LimitExceeded
            | bytes ->
                match ContentDigest.compute maximumBytes bytes with
                | Error error -> Error(AgentContentStoreFailure.InvalidContent error)
                | Ok digest ->
                    match ExactContentRef.tryCreate digest mediaType bytes.LongLength None with
                    | Error error -> Error(AgentContentStoreFailure.InvalidContent error)
                    | Ok reference ->
                        try
                            writeFile store digest bytes

                            match readFile maximumBytes store digest with
                            | Error error -> Error error
                            | Ok actual when actual <> bytes -> Error AgentContentStoreFailure.Corrupt
                            | Ok _ ->
                                AgentStore.retainContentObject
                                    store
                                    (ContentDigest.toText digest)
                                    mediaType
                                    bytes.LongLength
                                    now
                                |> Result.mapError AgentContentStoreFailure.Store
                                |> Result.map (fun _ -> reference)
                        with
                        | :? IOException as failure -> Error(AgentContentStoreFailure.Storage failure.Message)
                        | :? UnauthorizedAccessException as failure ->
                            Error(AgentContentStoreFailure.Storage failure.Message))

    let private outputProblem (limits: ContentLimits) message =
        ExactText.tryCreate limits.maxInlineUtf8Bytes message
        |> Result.mapError (sprintf "%A")
        |> Result.bind (fun text ->
            AgentContent.tryCreate limits [ ContentPart.Text text ]
            |> Result.mapError (sprintf "%A"))
        |> Result.map Problem.create
        |> Result.defaultWith (fun error -> invalidOp ("invalid output diagnostic: " + error))

    let private maximumObjectBytes (limits: ContentLimits) =
        let inlineBytes = int64 limits.maxParts * limits.maxInlineUtf8Bytes
        min (int64 Array.MaxLength) (max limits.maxReferencedBytes (inlineBytes + 1_048_576L))

    let internal record limits now store =
        function
        | None -> RecordedOutput.NoContent
        | Some content ->
            let bytes = Codec.encode content

            let digest =
                ContentDigest.compute bytes.LongLength bytes
                |> Result.defaultWith (fun error -> invalidOp (sprintf "bounded output digest failed: %A" error))

            match publish (maximumObjectBytes limits) now store "application/vnd.galatea.agent-content+json" bytes with
            | Ok reference -> RecordedOutput.Content(ExactContentRef.digest reference)
            | Error failure ->
                RecordedOutput.NotStored(digest, outputProblem limits (sprintf "output storage failed: %A" failure))

    let read maximumBytes store reference =
        AgentStore.withContentLock store (fun () ->
            let digest = ExactContentRef.digest reference

            AgentStore.readContentObject store (ContentDigest.toText digest)
            |> Result.mapError AgentContentStoreFailure.Store
            |> Result.bind (function
                | None -> Error AgentContentStoreFailure.Missing
                | Some row when
                    row.mediaType <> ExactContentRef.mediaType reference
                    || row.byteLength <> ExactContentRef.byteLength reference
                    ->
                    Error AgentContentStoreFailure.ReferenceMismatch
                | Some _ -> readFile maximumBytes store digest))
