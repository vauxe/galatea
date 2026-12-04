// Build avatar-native and the Debug App before running this opt-in hardware tool.
#r "Galatea.Protocol.dll"
#r "Galatea.Client.dll"
#r "StbImageSharp.dll"
#r "Wcwidth.dll"

open System
open System.IO
open System.Numerics
open System.IO.Compression
open System.Text
open System.Text.Json
open System.Diagnostics
open System.Security.Cryptography
open System.Runtime.InteropServices
open Galatea.Avatar

let arguments = fsi.CommandLineArgs |> Array.skip 1 |> Array.filter ((<>) "--")

if arguments.Length % 2 <> 0 then
    failwith "Use --model PATH --output DIRECTORY with optional --profile, --gpu, --columns, --rows, --motion-frames."

let supported =
    set
        [
            "--model"
            "--output"
            "--profile"
            "--motion-profile"
            "--motion-action"
            "--motion-view"
            "--glyphs"
            "--gpu"
            "--columns"
            "--rows"
            "--motion-frames"
        ]

let options = System.Collections.Generic.Dictionary<string, string>()

for pair in Array.chunkBySize 2 arguments do
    if not (supported.Contains pair[0]) || not (options.TryAdd(pair[0], pair[1])) then
        failwithf "Unknown or duplicate option: %s" pair[0]

let optional key =
    match options.TryGetValue key with
    | true, value -> Some value
    | _ -> None

let required key =
    optional key |> Option.defaultWith (fun () -> failwithf "Missing %s" key)

let integer key fallback minimum maximum =
    let value = optional key |> Option.map Int32.Parse |> Option.defaultValue fallback

    if value < minimum || value > maximum then
        failwithf "%s must be between %d and %d" key minimum maximum

    value

let columns = integer "--columns" 80 1 1024
let rows = integer "--rows" 24 1 1024
let motionFrames = integer "--motion-frames" 100 0 600

let motionAction =
    match optional "--motion-action" with
    | None
    | Some "wave" -> Action.Wave
    | Some "nod" -> Action.Nod
    | Some "dance" -> Action.Dance
    | Some "idle" -> Action.Idle
    | _ -> invalidArg "--motion-action" "Use idle, wave, nod, or dance."

let motionComposition =
    match optional "--motion-view" with
    | None
    | Some "portrait" -> Composition.UpperBody
    | Some "full" -> Composition.Full
    | _ -> invalidArg "--motion-view" "Use portrait or full."

let glyphMode =
    match optional "--glyphs" with
    | None
    | Some "full" -> CellDisplay.Chars
    | Some "braille" -> CellDisplay.Braille
    | Some "pixel" -> CellDisplay.Pixel
    | _ -> invalidArg "--glyphs" "Use full, pixel, or braille."

let modelPath = Path.GetFullPath(required "--model")
let output = Path.GetFullPath(required "--output")

if
    Directory.Exists output
    && not (Directory.EnumerateFileSystemEntries(output) |> Seq.isEmpty)
then
    failwith "Capture output must be absent or empty; previous evidence is never overwritten."

Directory.CreateDirectory(output) |> ignore

let hashFile path =
    use stream = File.OpenRead path in Convert.ToHexString(SHA256.HashData stream)

let repository = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "../.."))

let writeJson name value =
    File.WriteAllText(
        Path.Combine(output, name),
        JsonSerializer.Serialize(value, JsonSerializerOptions(WriteIndented = true))
    )

// Minimal RGB PNG writer using the platform's zlib implementation.
let png path width height (rgb: byte array) =
    if rgb.Length <> width * height * 3 then
        invalidArg "rgb" "RGB dimensions do not match."

    use file = File.Create path
    file.Write [| 137uy; 80uy; 78uy; 71uy; 13uy; 10uy; 26uy; 10uy |]

    let bigEndian value =
        [| byte (value >>> 24); byte (value >>> 16); byte (value >>> 8); byte value |]

    let chunk kind (data: byte array) =
        let content = Array.append (Encoding.ASCII.GetBytes(kind: string)) data
        let mutable crc = 0xffffffffu

        for b in content do
            crc <- crc ^^^ uint32 b

            for _ in 1..8 do
                crc <- (crc >>> 1) ^^^ (if crc &&& 1u = 1u then 0xedb88320u else 0u)

        file.Write(bigEndian data.Length)
        file.Write content
        file.Write(bigEndian (int (~~~crc)))

    chunk "IHDR" (Array.concat [ bigEndian width; bigEndian height; [| 8uy; 2uy; 0uy; 0uy; 0uy |] ])
    use compressed = new MemoryStream()

    do
        use zlib = new ZLibStream(compressed, CompressionLevel.Fastest, true)

        for y in 0 .. height - 1 do
            zlib.WriteByte 0uy
            zlib.Write(rgb, y * width * 3, width * 3)

    chunk "IDAT" (compressed.ToArray())
    chunk "IEND" Array.empty

let model = Model.load modelPath

let renderer =
    new StageRenderer.Renderer(
        model,
        ?gpu = optional "--gpu",
        ?materialProfile = optional "--profile",
        ?motionProfile = optional "--motion-profile"
    )

let atlasPath = Path.Combine(NativeLibraries.AssetDirectory, "shaders/glyphs.bin")

let coverageFor =
    match glyphMode with
    | CellDisplay.Chars ->
        let glyphs =
            GlyphAtlas.read atlasPath
            |> Array.map (fun g -> uint32 g.Codepoint, g.Coverage)
            |> dict

        fun codepoint x y -> float (glyphs[codepoint][y * 8 + x]) / 255.
    | CellDisplay.Pixel -> fun codepoint _ y -> if codepoint = 0x2580u && y < 8 then 1. else 0.
    | CellDisplay.Braille ->
        fun codepoint x y ->
            let row, column = y / 4, x / 4
            let bit = if row < 3 then column * 3 + row else 6 + column

            if codepoint = 32u || ((codepoint - 0x2800u) &&& (1u <<< bit)) = 0u then
                0.
            else
                let centerX, centerY = x % 4 = 1 || x % 4 = 2, y % 4 = 1 || y % 4 = 2

                // Four full samples and eight 34% samples give 42% coverage per dot.
                if centerX && centerY then 1.
                elif centerX || centerY then 0.34
                else 0.

let linearRgb =
    Array.init 256 (fun channel ->
        let srgb = float channel / 255.

        if srgb <= 0.04045 then
            srgb / 12.92
        else
            ((srgb + 0.055) / 1.055) ** 2.4)

let reconstruct coverage fg bg =
    if glyphMode = CellDisplay.Braille && coverage > 0. && coverage < 1. then
        let linear = linearRgb[bg] + coverage * (linearRgb[fg] - linearRgb[bg])

        let srgb =
            if linear <= 0.0031308 then
                linear * 12.92
            else
                1.055 * linear ** (1. / 2.4) - 0.055

        int (srgb * 255. + 0.5)
    else
        int (float bg + coverage * float (fg - bg) + 0.5)

let width, height = columns * 8, rows * 16

let sources =
    [ "src/Galatea.Client/Avatar"; "src/Galatea.App/Avatar" ]
    |> Seq.collect (fun path ->
        Directory.EnumerateFiles(Path.Combine(repository, path), "*", SearchOption.AllDirectories))
    |> Seq.filter (fun p ->
        [ ".fs"; ".c"; ".cpp"; ".h"; ".wgsl"; ".bin" ]
        |> List.contains (Path.GetExtension p))
    |> Seq.sort
    |> Seq.map (fun p ->
        {|
            path = Path.GetRelativePath(repository, p)
            sha256 = hashFile p
        |})
    |> Seq.toArray

let textures =
    model.Textures
    |> Array.mapi (fun index t ->
        {|
            index = index
            width = t.Width
            height = t.Height
            decodedRgbaSha256 = Convert.ToHexString(SHA256.HashData(t.Rgba))
        |})

let binaryFiles =
    [|
        yield Path.Combine(NativeLibraries.Directory, "Galatea.Client.dll")
        yield Path.Combine(NativeLibraries.Directory, "Galatea.Protocol.dll")
        yield!
            Directory.GetFiles(NativeLibraries.AssetDirectory)
            |> Array.filter (fun p -> [ ".so"; ".dll"; ".dylib" ] |> List.contains (Path.GetExtension p))
        yield! Directory.GetFiles(Path.Combine(NativeLibraries.AssetDirectory, "shaders"))
    |]
    |> Array.map (fun p -> {| path = p; sha256 = hashFile p |})

writeJson
    "manifest.json"
    {|
        capturedUtc = DateTimeOffset.UtcNow
        model = modelPath
        modelSha256 = hashFile modelPath
        modelName = model.Name
        renderer = renderer.Description
        runtime = RuntimeInformation.FrameworkDescription
        operatingSystem = RuntimeInformation.OSDescription
        columns = columns
        rows = rows
        sampleWidth = width
        sampleHeight = height
        atlasSha256 = hashFile atlasPath
        profile = optional "--profile"
        profileSha256 = optional "--profile" |> Option.map hashFile
        motionProfile = optional "--motion-profile"
        motionProfileSha256 =
            optional "--motion-profile"
            |> Option.bind (fun p ->
                if String.Equals(p, "authored", StringComparison.OrdinalIgnoreCase) then
                    None
                else
                    Some(hashFile p))
        textures = textures
        sources = sources
        binaries = binaryFiles
        motionSampleRate = 10
        terminalScreenshot = "Not captured. Reconstructed coverage and ANSI are not a terminal screenshot."
    |}

let reports = ResizeArray<obj>()

let capture name (state: SceneState) =
    let frame =
        renderer.CaptureFrame(
            { state with
                Mode = AvatarRenderMode.Cell glyphMode
            },
            columns,
            rows
        )

    let source = Array.zeroCreate<byte>(width * height * 3)
    let reconstructed = Array.zeroCreate<byte> source.Length
    let mutable squaredError = 0.
    let mutable occupied = 0

    for y in 0 .. height - 1 do
        for x in 0 .. width - 1 do
            let i = y * width + x
            let sample = frame.Samples[i * 2]
            let cell = ((y / 16) * columns + x / 8) * 5
            let coverage = coverageFor frame.Cells[cell] (x % 8) (y % 16)
            let onModel = sample >>> 24 <> 0u

            if onModel then
                occupied <- occupied + 1

            for channel in 0..2 do
                let actual = int ((sample >>> (channel * 8)) &&& 255u)
                let fg = int ((frame.Cells[cell + 1] >>> ((2 - channel) * 8)) &&& 255u)
                let bg = int ((frame.Cells[cell + 2] >>> ((2 - channel) * 8)) &&& 255u)
                let predicted = reconstruct coverage fg bg
                source[i * 3 + channel] <- byte actual
                reconstructed[i * 3 + channel] <- byte predicted

                if onModel then
                    squaredError <- squaredError + float ((actual - predicted) * (actual - predicted))

    if occupied = 0 then
        failwithf "%s contains no model samples" name

    png (Path.Combine(output, name + "-source.png")) width height source
    png (Path.Combine(output, name + "-glyphs.png")) width height reconstructed
    let ansi = StringBuilder("\u001b[0m")

    for y in 0 .. rows - 1 do
        for x in 0 .. columns - 1 do
            let cell = (y * columns + x) * 5
            let fg, bg = frame.Cells[cell + 1], frame.Cells[cell + 2]

            ansi.Append(
                sprintf
                    "\u001b[38;2;%d;%d;%dm\u001b[48;2;%d;%d;%dm%s"
                    ((fg >>> 16) &&& 255u)
                    ((fg >>> 8) &&& 255u)
                    (fg &&& 255u)
                    ((bg >>> 16) &&& 255u)
                    ((bg >>> 8) &&& 255u)
                    (bg &&& 255u)
                    (Char.ConvertFromUtf32(int frame.Cells[cell]))
            )
            |> ignore

        ansi.Append("\u001b[0m\n") |> ignore

    File.WriteAllText(Path.Combine(output, name + ".ansi"), ansi.ToString())
    writeJson (name + "-cells.json") frame.Cells

    reports.Add(
        box
            {|
                name = name
                time = state.Time
                yaw = state.Yaw
                pitch = state.Pitch
                zoom = state.Zoom
                composition = string state.Composition
                action = string state.Action
                actionStart = state.ActionStart
                expression = string state.Expression
                speakingUntil = state.SpeakingUntil
                pan = [| state.Pan.X; state.Pan.Y; state.Pan.Z |]
                gaze = [| state.Gaze.X; state.Gaze.Y |]
                occupiedSamples = occupied
                modelRgbRmse = sqrt (squaredError / float (occupied * 3))
            |}
    )

    printfn "Captured %s" name

try
    for name, state in
        [
            "front", Scene.initial
            "close",
            { Scene.initial with
                Composition = Composition.Close
            }
            "left", { Scene.initial with Yaw = -0.75f }
            "right", { Scene.initial with Yaw = 0.75f }
            "side", { Scene.initial with Yaw = 1.5f }
            "full", Scene.fullView Scene.initial
        ] do
        renderer.Reset()

        let settled =
            if (optional "--motion-profile").IsSome then
                for step in 0..36 do
                    use _ = renderer.RenderFrame({ state with Time = float step / 30. }, 16, 8)
                    ()

                { state with Time = 1.2 }
            else
                state

        capture name settled

    renderer.Reset()

    for i in 0 .. motionFrames - 1 do
        let time = float i / 10.

        capture
            (sprintf "motion-%03d" i)
            { Scene.initial with
                Time = time
                Yaw = 0.7f * sin (float32 time * 0.6f)
                Composition = motionComposition
                Action = motionAction
                Gaze = Vector2(0.8f * sin (float32 time), 0.3f * sin (float32 time * 0.6f))
                Expression = Expression.Happy
                SpeakingUntil = 10.
            }

    writeJson "frames.json" (reports.ToArray())
    renderer.Reset()

    for _ in 1..5 do
        use frame =
            renderer.RenderFrame(
                { Scene.initial with
                    Mode = AvatarRenderMode.Cell glyphMode
                },
                columns,
                rows
            )

        ()

    let timings =
        Array.init 60 (fun i ->
            let timer = Stopwatch.StartNew()

            use frame =
                renderer.RenderFrame(
                    { Scene.initial with
                        Mode = AvatarRenderMode.Cell glyphMode
                        Time = float i / 30.
                    },
                    columns,
                    rows
                )

            timer.Elapsed.TotalMilliseconds)

    let sorted = Array.sort timings

    writeJson
        "timing.json"
        {|
            captureEnabled = false
            warmupFrames = 5
            samples = timings.Length
            medianMilliseconds = sorted[sorted.Length / 2]
            p95Milliseconds = sorted[int (ceil (float sorted.Length * 0.95)) - 1]
            maximumMilliseconds = Array.max sorted
            frameMilliseconds = timings
            scope =
                "Managed RenderFrame through GPU readback; excludes worker pipe, terminal output, and physical presentation."
        |}

    printfn "Renderer: %s; warm P95 %.2f ms" renderer.Description sorted[56]

    for _ in 1..5 do
        use frame = renderer.RenderPixels(Scene.initial, width, height)
        ()

    let pixelTimings =
        Array.init 60 (fun i ->
            let timer = Stopwatch.StartNew()

            use frame =
                renderer.RenderPixels(
                    { Scene.initial with
                        Mode = AvatarRenderMode.Cell glyphMode
                        Time = float i / 30.
                    },
                    width,
                    height
                )

            timer.Elapsed.TotalMilliseconds)

    let pixelSorted = Array.sort pixelTimings

    writeJson
        "pixel-timing.json"
        {|
            captureEnabled = false
            warmupFrames = 5
            samples = pixelTimings.Length
            width = width
            height = height
            medianMilliseconds = pixelSorted[pixelSorted.Length / 2]
            p95Milliseconds = pixelSorted[int (ceil (float pixelSorted.Length * 0.95)) - 1]
            maximumMilliseconds = Array.max pixelSorted
            frameMilliseconds = pixelTimings
            scope =
                "Managed RenderPixels through GPU readback; excludes window upload, display scheduling, and physical presentation."
        |}
finally
    (renderer :> IDisposable).Dispose()
