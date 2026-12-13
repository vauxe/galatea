namespace Galatea

open System
open System.IO
open System.Text
open System.Text.Json
open System.Threading.Tasks

module internal ResultWorkflow =
    type ResultBuilder() =
        member _.Return value = Ok value
        member _.ReturnFrom(value: Result<_, _>) = value
        member _.Bind(value, next) = Result.bind next value
        member _.Zero() = Ok()
        member _.Delay body = body
        member _.Run body = body ()
        member _.Combine(value, next) = Result.bind next value

        member _.TryFinally(body, cleanup) =
            try
                body ()
            finally
                cleanup ()

        member _.Using(resource: #IDisposable, body) =
            use resource = resource
            body resource

        member _.While(guard, body) =
            let mutable outcome = Ok()

            while Result.isOk outcome && guard () do
                outcome <- body ()

            outcome

        member this.For(values: seq<_>, body) =
            use iterator = values.GetEnumerator()
            this.While(iterator.MoveNext, fun () -> body iterator.Current)

    let result = ResultBuilder()

    let check condition detail =
        if condition then Ok() else Error detail

    let ofOption detail value =
        Option.map Ok value |> Option.defaultValue (Error detail)

    let traverseOption action value =
        value |> Option.map (action >> Result.map Some) |> Option.defaultValue (Ok None)

    let traverse action values =
        let rec collect acc =
            function
            | [] -> Ok(List.rev acc)
            | x :: xs ->
                match action x with
                | Ok v -> collect (v :: acc) xs
                | Error e -> Error e

        collect [] values

module internal Utf8 =
    let private encoding = UTF8Encoding(false, true)
    let encode (text: string) = encoding.GetBytes text
    let decode (bytes: byte[]) = encoding.GetString bytes

module internal StrictJson =
    let private valid read =
        try
            Some(read ())
        with :? InvalidOperationException ->
            None

    let text (e: JsonElement) =
        valid e.GetString |> Option.bind Option.ofObj

    let validPropertyName (p: JsonProperty) =
        valid (fun () -> p.Name) |> Option.isSome

    let private number parse (e: JsonElement) =
        if e.ValueKind <> JsonValueKind.Number then
            None
        else
            match parse e with
            | true, n -> Some n
            | _ -> None

    let tryInt32 = number _.TryGetInt32()
    let trySingle = number _.TryGetSingle() >> Option.filter Single.IsFinite

    let fields allowed (e: JsonElement) =
        let seen = Collections.Generic.HashSet<string>()

        let accept (p: JsonProperty) =
            validPropertyName p
            && seen.Add p.Name
            && (List.isEmpty allowed || List.contains p.Name allowed)

        ResultWorkflow.check
            (e.ValueKind = JsonValueKind.Object && Seq.forall accept (e.EnumerateObject()))
            "Expected an object with valid, unique fields."

    let parseObject subject (json: string) =
        try
            let e = JsonElement.Parse json
            fields [] e |> Result.map (fun () -> e)
        with :? JsonException as ex ->
            Error $"{subject}: {ex.Message}"

    let write action =
        use stream = new MemoryStream()
        use writer = new Utf8JsonWriter(stream)
        writer.WriteStartObject()
        action writer
        writer.WriteEndObject()
        writer.Flush()
        Utf8.decode (stream.ToArray())

module internal SafeFs =
    let openUnderRoot (root: string) (relPath: string) =
        let handle =
            Engine.Workspace.openNoFollowUnderRoot root relPath
            |> Result.defaultWith (IOException >> raise)

        try
            if UnixFileStatus.handleType handle <> 0x8000 then
                raise (IOException $"Expected regular file: {relPath}")

            new FileStream(handle, FileAccess.Read)
        with _ ->
            handle.Dispose()
            reraise ()

    let private filePath (path: string) =
        if String.IsNullOrEmpty path then
            raise (IOException "Expected a file path.")

        let full = Path.GetFullPath path

        match Path.GetDirectoryName full with
        | NonNull parent when Path.GetFileName full <> "" -> full, parent
        | _ -> raise (IOException $"Expected a file path: {path}")

    let openFile (path: string) =
        let full, parent = filePath path

        let root =
            HostPaths.resolveRealPath parent |> Result.defaultWith (IOException >> raise)

        openUnderRoot root (Path.GetFileName full)

    let syncDirectory = UnixFileStatus.syncDirectory

    let replaceFile (path: string) (bytes: byte[]) =
        let path, parent = filePath path
        let mutable moved = false
        let temp = path + "." + Path.GetRandomFileName()

        let options =
            FileStreamOptions(Mode = FileMode.CreateNew, Access = FileAccess.Write)

        options.UnixCreateMode <- enum<UnixFileMode> 0o600

        // Own the temporary entry before registering cleanup. CreateNew can fail on a collision.
        let file = new FileStream(temp, options)

        try
            do
                use stream = file
                stream.Write bytes
                stream.Flush true

            File.Move(temp, path, true)
            moved <- true
            syncDirectory parent
        finally
            if not moved then
                try
                    File.Delete temp
                with
                | :? IOException
                | :? UnauthorizedAccessException -> ()

module internal BoundedIO =
    let readOpenFile limit subject (stream: FileStream) =
        let length = stream.Length

        if length > int64 limit then
            raise (InvalidDataException $"{subject} exceeds {limit} bytes.")

        let bytes = Array.zeroCreate<byte>(int length)
        stream.ReadExactly bytes

        if stream.ReadByte() <> -1 then
            raise (IOException $"{subject} changed during read.")

        bytes

    let readUnderRoot limit subject root relPath =
        use stream = SafeFs.openUnderRoot root relPath
        readOpenFile limit subject stream

    let readDirectFile limit subject path =
        use stream = SafeFs.openFile path
        readOpenFile limit subject stream

    let readUtf8File limit subject path =
        readDirectFile limit subject path |> Utf8.decode

    let tryReadUtf8File limit subject path =
        try
            Ok(readUtf8File limit subject path)
        with
        | :? IOException
        | :? UnauthorizedAccessException
        | :? InvalidDataException
        | :? DecoderFallbackException as e -> Error e

    let readStreamUsing limit overflow (read: Memory<byte> -> ValueTask<int>) =
        task {
            use stream = new MemoryStream()
            let buffer = Array.zeroCreate<byte> 16384
            let mutable more = true

            while more do
                let! n = read (Memory buffer)

                if stream.Length + int64 n > limit then
                    raise (overflow ())

                stream.Write(buffer, 0, n)
                more <- n > 0

            return stream.ToArray()
        }
