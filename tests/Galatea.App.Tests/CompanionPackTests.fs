module Galatea.App.CompanionPackTests

open Galatea.App.Fixtures
open System
open System.Buffers.Binary
open System.IO
open System.IO.Compression
open System.Net
open System.Net.Http
open System.Numerics
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.App.ImageFixture
open Galatea.Avatar
open Galatea.Terminal

open Galatea.App.CompanionPackFixture

let private packTests =
    testList
        "packs"
        [
            testCase "PNG decode converts a linear ICC profile to premultiplied sRGB bytes"
            <| fun () ->
                let image =
                    OneImage.Image.FromPixels<OneImage.Rgba32>(
                        ReadOnlySpan [| OneImage.Rgba32(64uy, 0uy, 0uy, 255uy) |],
                        1,
                        1
                    )

                let encoded =
                    image.AssignProfile(OneImage.ColorProfile.LinearSrgb)
                    |> encode OneImage.PngFormat.Instance (OneImage.SaveOptions())

                Expect.isTrue
                    (OneImage.Image.Load(ReadOnlyMemory encoded).ColorProfile.IsLinear)
                    "the fixture PNG carries its linear profile"

                let decoded = CompanionValidation.decodePng encoded |> ok
                Expect.sequenceEqual decoded.Pixels [| 137uy; 0uy; 0uy; 255uy |] "linear red 64 encodes as sRGB red 137"
            testCase "options strict JSON round trip"
            <| fun () ->
                for mode in
                    [
                        CompanionMode.Auto
                        CompanionMode.Off
                        CompanionMode.Character "whale_2-girl"
                    ] do
                    for display in CellDisplay.Ordered do
                        let options =
                            { CompanionOptions.defaults with
                                Mode = mode
                                Display = display
                                Emotes = false
                            }

                        Expect.equal
                            (CompanionOptions.toJson options |> CompanionOptions.tryParse |> ok)
                            options
                            "preferences round trip"

                use empty = JsonDocument.Parse "{}"
                Expect.equal (CompanionOptions.tryParse empty.RootElement |> ok) CompanionOptions.defaults "defaults"

                for color, expected in
                    [
                        StageColor.Color, """{"mode":"auto","display":"chars","emotes":true}"""
                        StageColor.Mono, """{"mode":"auto","display":"chars","color":"mono","emotes":true}"""
                    ] do
                    let options =
                        { CompanionOptions.defaults with
                            Color = color
                        }

                    Expect.equal ((CompanionOptions.toJson options).GetRawText()) expected "legacy option bytes"
            testCase "invalid options preserve field error precedence"
            <| fun () ->
                for raw, expected in
                    [
                        """{"mode":false,"display":"bad","color":false,"emotes":null}""",
                        "$.emotes has the wrong value type"
                        """{"extra":0,"emotes":null}""", "$.extra is not a known field"
                        """{"extra":0,"display":"chars","displ\u0061y":"pixel"}""", "$.display is repeated"
                    ] do
                    use document = JsonDocument.Parse raw
                    Expect.equal (CompanionOptions.tryParse document.RootElement) (Error expected) raw
            testList
                "invalid preferences"
                [
                    for text in
                        [
                            "{\"extra\":true}"
                            "{\"mode\":\"../escape\"}"
                            "{\"mode\":\"A\"}"
                            "{\"display\":\"bad\"}"
                            "{\"emotes\":null}"
                            "{\"emotes\":false,\"emotes\":true}"
                            "[]"
                        ] do
                        testCase text
                        <| fun () ->
                            use document = JsonDocument.Parse text
                            CompanionOptions.tryParse document.RootElement |> refused
                ]
            testCase "valid pack resolves absolute paths and attribution"
            <| fun () ->
                use fixture = new PackFixture()
                let pack = fixture.Load()
                Expect.equal pack.Id "deepseek" "id"
                Expect.equal pack.RootDirectory fixture.Root "root"
                Expect.isTrue (Path.IsPathFullyQualified pack.LicensePath) "resolved license"
                Expect.isTrue (File.Exists pack.Poses[PoseSlot.Natural]) "resolved natural"
            testList
                "invalid manifests"
                [
                    for name, before, after in
                        [
                            "schema", "\"schema_version\":1", "\"schema_version\":2"
                            "unknown", "\"schema_version\":1", "\"extra\":1,\"schema_version\":1"
                            "duplicate", "\"schema_version\":1", "\"schema_version\":1,\"schema_version\":1"
                            "traversal", "pose.png", "../pose.png"
                            "rooted", "pose.png", "/tmp/pose.png"
                            "backslash", "pose.png", "poses\\\\pose.png"
                            "no natural", "\"natural\":\"pose.png\"", "\"duty\":\"pose.png\""
                            "face bounds", "\"x\":8", "\"x\":30"
                            "canvas", "\"width\":32", "\"width\":0"
                            "unsafe id", "\"id\":\"deepseek\"", "\"id\":\"../bad\""
                            "unknown pose", "\"natural\":\"pose.png\"", "\"bad\":\"pose.png\""
                            "empty license", "\"license_file\":\"LICENSE.txt\"", "\"license_file\":\"\""
                            "unknown face property", "\"rotation_deg\":0", "\"rotation_deg\":0,\"extra\":0"
                        ] do
                        testCase name
                        <| fun () ->
                            use fixture = new PackFixture()
                            fixture.Manifest(manifest.Replace(before, after, StringComparison.Ordinal))
                            CompanionPack.load CancellationToken.None fixture.Root |> refused
                ]
            testCase "invalid manifests preserve field error precedence"
            <| fun () ->
                use fixture = new PackFixture()

                for raw, expected in
                    [
                        """{"schema_version":"invalid","id":false,"overlays":null}""", "$.overlays must be an object"
                        """{"schema_version":"invalid","id":false}""", "$.id has the wrong value type"
                        """{"schema_version":1}""", "$.id is required"
                        "{}", "$.schema_version is required"
                        """{"extra":0,"overlays":null}""", "$.extra is not a known field"
                        """{"extra":0,"id":"first","\u0069d":"second"}""", "$.id is repeated"
                        """{"extra":0,"other":0,"oth\u0065r":1}""", "$.other is repeated"
                        """{"extra":0,"\uD800":1}""", "$ contains an invalid property name"
                        """{"face_rect":{"x":false,"rotation_deg":1e80}}""",
                        "$.face_rect.rotation_deg has the wrong value type"
                        """{"face_rect":{"x":0}}""", "$.face_rect.y is required"
                        """{"face_rect":{"extra":0,"rotation_deg":false}}""", "$.face_rect.extra is not a known field"
                        """{"face_rect":{"extra":0,"x":0,"\u0078":1}}""", "$.face_rect.x is repeated"
                    ] do
                    fixture.Manifest raw

                    Expect.equal
                        (CompanionPack.load CancellationToken.None fixture.Root |> Result.map ignore)
                        (Error expected)
                        raw
            testCase "missing empty oversized files and symbolic links are rejected"
            <| fun () ->
                use fixture = new PackFixture()
                let license = Path.Combine(fixture.Root, "LICENSE.txt")
                File.Delete license
                CompanionPack.load CancellationToken.None fixture.Root |> refused
                File.WriteAllText(license, "")
                CompanionPack.load CancellationToken.None fixture.Root |> refused
                File.WriteAllText(license, "license")
                let pose = Path.Combine(fixture.Root, "pose.png")
                File.Delete pose
                File.CreateSymbolicLink(pose, Path.Combine(fixture.Root, "green.png")) |> ignore
                CompanionPack.load CancellationToken.None fixture.Root |> refused
                File.Delete pose
                File.WriteAllBytes(pose, Array.zeroCreate (8 * 1024 * 1024 + 1))
                CompanionPack.load CancellationToken.None fixture.Root |> refused
                fixture.Manifest(String.replicate 65537 " ")
                CompanionPack.load CancellationToken.None fixture.Root |> refused
            testCase "relative directories and symbolic link roots are refused"
            <| fun () ->
                CompanionPack.load CancellationToken.None "relative" |> refused
                use fixture = new PackFixture()
                let link = fixture.Root + "-link"

                try
                    Directory.CreateSymbolicLink(link, fixture.Root) |> ignore
                    CompanionPack.load CancellationToken.None link |> refused
                finally
                    Directory.Delete link
            testCase "reserved mode names are refused as pack and release IDs"
            <| fun () ->
                for id in [ "auto"; "off"; "AUTO"; "Off" ] do
                    use fixture = new PackFixture()

                    fixture.Manifest(
                        manifest.Replace("\"id\":\"deepseek\"", $"\"id\":\"%s{id}\"", StringComparison.Ordinal)
                    )

                    let root = Path.Combine(fixture.Root, "catalog")
                    let candidate = Path.Combine(root, "candidate")
                    Directory.CreateDirectory candidate |> ignore

                    for file in Directory.GetFiles fixture.Root do
                        File.Copy(file, Path.Combine(candidate, Path.GetFileName file))

                    Expect.equal
                        (CompanionPack.load CancellationToken.None candidate)
                        (Error "Invalid companion ID.")
                        id

                    Expect.equal
                        (CompanionCatalog.discover CancellationToken.None root)
                        ([], [ "candidate: Invalid companion ID." ])
                        $"discovery rejects %s{id}"

                    let bytes = packZip fixture ""
                    let spec = { release bytes with Id = id }
                    let installed = Path.Combine(fixture.Root, "installed")

                    Expect.equal
                        (CompanionPackInstaller.installZipBytes installed spec bytes)
                        (Error "Invalid release character ID.")
                        $"installation rejects %s{id}"

                    Expect.isFalse (Directory.Exists installed) "rejection precedes staging"
            testCase "catalog discovers sorted valid packs reports broken packs and matches models"
            <| fun () ->
                use fixture = new PackFixture()
                let root = Path.Combine(fixture.Root, "catalog")
                Directory.CreateDirectory root |> ignore

                Expect.equal
                    (CompanionCatalog.discover CancellationToken.None (Path.Combine(root, "missing")))
                    ([], [])
                    "no installation"

                let pack = fixture.Load()

                let other =
                    { pack with
                        Id = "claude"
                        ModelMatch = [ "anthropic"; "claude" ]
                    }

                let broken = Path.Combine(root, "broken")
                Directory.CreateDirectory broken |> ignore
                let bytes = packZip fixture ""

                let installed =
                    CompanionPackInstaller.installZipBytes root (release bytes) bytes |> ok

                let packs, errors = CompanionCatalog.discover CancellationToken.None root
                Expect.equal (List.map (fun (pack: CompanionPack) -> pack.Id) packs) [ "deepseek" ] "valid packs"
                Expect.equal errors.Length 1 "nonfatal broken folder"

                let choose mode model provider defaultId =
                    CompanionCatalog.resolve mode model provider defaultId [ other; installed ]
                    |> Option.map _.Id

                Expect.equal
                    (choose CompanionMode.Auto (Some "DEEPSEEK-v3") (Some "anthropic") None)
                    (Some "deepseek")
                    "model takes priority"

                Expect.equal (choose CompanionMode.Auto None (Some "Anthropic") None) (Some "claude") "provider match"
                Expect.equal (choose CompanionMode.Auto None None (Some "claude")) (Some "claude") "configured default"
                Expect.equal (choose CompanionMode.Auto None None None) (Some "deepseek") "deepseek fallback"

                Expect.equal
                    (choose (CompanionMode.Character "CLAUDE") None None None)
                    (Some "claude")
                    "explicit case insensitive"

                Expect.isNone (choose CompanionMode.Off None None None) "off"
                Expect.isNone (choose (CompanionMode.Character "absent") None None None) "missing explicit pack"

                Expect.equal
                    (CompanionCatalog.resolve CompanionMode.Auto None None None [ other ]
                     |> Option.map _.Id)
                    (Some "claude")
                    "first pack fallback"

                Expect.isNone (CompanionCatalog.resolve CompanionMode.Auto None None None []) "empty catalog"
            testList
                "zip layout"
                [
                    for prefix in [ ""; "deepseek/" ] do
                        testCase (if prefix = "" then "root" else "single folder")
                        <| fun () ->
                            use fixture = new PackFixture()
                            let bytes = packZip fixture prefix
                            let spec = release bytes
                            let root = Path.Combine(fixture.Root, "installed")
                            let pack = CompanionPackInstaller.installZipBytes root spec bytes |> ok

                            Expect.equal
                                (pack.RootDirectory |> Path.GetDirectoryName)
                                root
                                "version resides beside the logical pack"

                            Expect.equal
                                (CompanionPack.load CancellationToken.None (Path.Combine(root, "deepseek")) |> ok)
                                pack
                                "active pointer resolves"

                            Expect.isEmpty (Directory.GetDirectories(root, ".stage-*")) "staging removed"
                ]
            testCase "reinstalling identical archive bytes keeps one asset directory"
            <| fun () ->
                use fixture = new PackFixture()
                let root = Path.Combine(fixture.Root, "installed")
                let bytes = packZip fixture ""

                let install () =
                    CompanionPackInstaller.installZipBytes root (release bytes) bytes |> ok

                let first = install ()
                let second = install ()
                Expect.equal second.RootDirectory first.RootDirectory "same verified archive has one version"

                Expect.sequenceEqual
                    (Directory.GetDirectories(root, ".pack-*"))
                    [ first.RootDirectory ]
                    "one version on disk"

                Expect.isEmpty (Directory.GetDirectories(root, ".stage-*")) "no private staging left"

                let license = File.ReadAllBytes first.LicensePath
                license[0] <- license[0] ^^^ 1uy
                File.WriteAllBytes(first.LicensePath, license)
                CompanionPackInstaller.installZipBytes root (release bytes) bytes |> refused
                Expect.isEmpty (Directory.GetDirectories(root, ".stage-*")) "a changed version is not reused"

            testCase "catalog discovery observes cancellation"
            <| fun () ->
                use fixture = new PackFixture()
                use stop = new CancellationTokenSource()
                stop.Cancel()

                Expect.throwsT<OperationCanceledException>
                    (fun () -> CompanionCatalog.discover stop.Token fixture.Root |> ignore)
                    "cancelled discovery does not begin a decode"

            testCase "cancelling at the publication boundary leaves the active revision intact"
            <| fun () ->
                use fixture = new PackFixture()
                let root = Path.Combine(fixture.Root, "installed")
                let destination = Path.Combine(root, "deepseek")
                let bytes = packZip fixture ""

                let installed =
                    CompanionPackInstaller.installZipBytes root (release bytes) bytes |> ok

                let replacement = fixture.Load()

                use stop = new CancellationTokenSource()
                stop.Cancel()

                Expect.throwsT<OperationCanceledException>
                    (fun () ->
                        CompanionPackInstaller.publishValidated stop.Token (String('a', 64)) destination replacement
                        |> ignore)
                    "cancellation reaches publication"

                Expect.equal (CompanionPack.load CancellationToken.None destination |> ok) installed "still active"

                Expect.sequenceEqual
                    (Directory.GetDirectories(root, ".pack-*"))
                    [ installed.RootDirectory ]
                    "no new version"
            testCase "pinned digest is validated before attempting ZIP parsing"
            <| fun () ->
                let bytes = [| 1uy; 2uy |]

                let spec =
                    { release bytes with
                        Sha256 = String.replicate 64 "0"
                    }

                match CompanionPackInstaller.installZipBytes "/unused" spec bytes with
                | Error error -> Expect.stringContains error "SHA-256 mismatch" "digest check precedes archive parser"
                | Ok _ -> failtest "invalid digest accepted"

                for digest in [ ""; String.replicate 64 "z"; String.replicate 63 "0" ] do
                    CompanionPackInstaller.verifySha256 digest bytes |> refused

                CompanionPackInstaller.verifySha256 ((release bytes).Sha256.ToLowerInvariant()) bytes
                |> ok
            testCase "corrupt ZIP metadata and compressed entries return errors and remove staging"
            <| fun () ->
                use fixture = new PackFixture()
                let compressed = zipFiles [ "pack.json", Encoding.UTF8.GetBytes manifest, None ]

                let dataOffset =
                    30
                    + int (BitConverter.ToUInt16(compressed, 26))
                    + int (BitConverter.ToUInt16(compressed, 28))

                compressed[dataOffset] <- 0x07uy

                use memory = new MemoryStream(compressed, false)
                use archive = new ZipArchive(memory, ZipArchiveMode.Read)
                use entry = archive.Entries[0].Open()

                Expect.throwsT<InvalidDataException>
                    (fun () -> entry.CopyTo Stream.Null)
                    "fixture has corrupt deflate data"

                for bytes in [ [| 1uy; 2uy; 3uy |]; compressed ] do
                    let root = Path.Combine(fixture.Root, "installed")
                    CompanionPackInstaller.installZipBytes root (release bytes) bytes |> refused
                    Expect.isEmpty (Directory.GetFileSystemEntries root) "corrupt archive staging removed"

            testList
                "truncated PNG updates"
                [
                    for asset in [ "pose.png"; "green.png"; "overlay.png" ] do
                        testCase asset
                        <| fun () ->
                            use fixture = new PackFixture()
                            writePng (Path.Combine(fixture.Root, "overlay.png")) 8 8 Colors.white false

                            fixture.Manifest(
                                manifest.Replace(
                                    "\"overlays\":{}",
                                    "\"overlays\":{\"sparkle\":\"overlay.png\"}",
                                    StringComparison.Ordinal
                                )
                            )

                            let root = Path.Combine(fixture.Root, "installed")
                            let bytes = packZip fixture ""

                            let installed =
                                CompanionPackInstaller.installZipBytes root (release bytes) bytes |> ok

                            File.WriteAllBytes(
                                Path.Combine(fixture.Root, asset),
                                [| 137uy; 80uy; 78uy; 71uy; 13uy; 10uy; 26uy; 10uy |]
                            )

                            CompanionPack.load CancellationToken.None fixture.Root |> refused
                            let invalid = packZip fixture ""
                            CompanionPackInstaller.installZipBytes root (release invalid) invalid |> refused

                            let retained =
                                CompanionPack.load CancellationToken.None (Path.Combine(root, "deepseek")) |> ok

                            Expect.equal retained.AssetRevision installed.AssetRevision "working pack remains active"
                            Expect.isEmpty (Directory.GetDirectories(root, ".stage-*")) "invalid staging removed"

                            Expect.equal
                                (Directory.GetDirectories(root, ".pack-*") |> Array.toList)
                                [ installed.RootDirectory ]
                                "only the valid version remains"
                ]

            testCase "PNG decoding rejects incomplete streams and dimensions outside the asset limit"
            <| fun () ->
                use fixture = new PackFixture()
                let pose = Path.Combine(fixture.Root, "pose.png")
                let original = File.ReadAllBytes pose
                File.WriteAllBytes(pose, original[..40])
                CompanionPack.load CancellationToken.None fixture.Root |> refused

                for width, height in [ 4097, 1; 1, 4097 ] do
                    writePng pose width height Colors.white false
                    CompanionPack.load CancellationToken.None fixture.Root |> refused

                writePng pose 4096 1 Colors.white false
                fixture.Load() |> ignore

            testCase "updates retain the previous reader snapshot without needing delete permissions"
            <| fun () ->
                use fixture = new PackFixture()
                let root = Path.Combine(fixture.Root, "installed")
                let bytes = packZip fixture ""

                let installed =
                    CompanionPackInstaller.installZipBytes root (release bytes) bytes |> ok

                let pose (pack: CompanionPack) = pack.Poses[PoseSlot.Natural]
                let original = File.ReadAllBytes(pose installed)
                let blocked = Path.Combine(installed.RootDirectory, "blocked")
                Directory.CreateDirectory blocked |> ignore
                let file = Path.Combine(blocked, "keep.txt")
                File.WriteAllText(file, "old backup")
                let permissions = File.GetUnixFileMode blocked

                try
                    File.SetUnixFileMode(blocked, UnixFileMode.UserRead ||| UnixFileMode.UserExecute)

                    Expect.throwsT<UnauthorizedAccessException>
                        (fun () -> File.Delete file)
                        "fixture prevents backup deletion"

                    writePng (Path.Combine(fixture.Root, "pose.png")) 32 48 Colors.magenta true
                    let updated = packZip fixture "deepseek/"

                    let active =
                        CompanionPackInstaller.installZipBytes root (release updated) updated |> ok

                    Expect.notEqual active.AssetRevision installed.AssetRevision "new artwork committed"

                    Expect.equal
                        (CompanionPack.load CancellationToken.None (Path.Combine(root, "deepseek")) |> ok)
                        active
                        "new readers see the published snapshot"

                    Expect.equal (File.ReadAllBytes(pose installed)) original "old readers retain their original asset"
                    Expect.isTrue (File.Exists file) "undeletable files in the old version are retained"
                    Expect.isEmpty (Directory.GetDirectories(root, ".stage-*")) "staging is not retained"
                finally
                    for directory in Directory.GetDirectories(root, "blocked", SearchOption.AllDirectories) do
                        File.SetUnixFileMode(directory, permissions)

            testList
                "unsafe archive"
                [
                    for name, attributes in
                        [
                            "../escape", None
                            "/absolute", None
                            "a\\b", None
                            "C:/drive", None
                            "link", Some(0xA000 <<< 16)
                        ] do
                        testCase name
                        <| fun () ->
                            use fixture = new PackFixture()
                            let bytes = zipFiles [ name, [| 1uy |], attributes ]
                            let root = Path.Combine(fixture.Root, "installed")
                            CompanionPackInstaller.installZipBytes root (release bytes) bytes |> refused
                            Expect.isEmpty (Directory.GetFileSystemEntries root) "error removes staging"
                ]
            testCase "archive entry and inflation budgets are enforced"
            <| fun () ->
                use fixture = new PackFixture()

                for bytes in
                    [
                        zipFiles [ for i in 0..128 -> string i, [||], None ]
                        zipFiles [ "bomb", Array.zeroCreate (32 * 1024 * 1024 + 1), None ]
                    ] do
                    CompanionPackInstaller.installZipBytes
                        (Path.Combine(fixture.Root, "installed"))
                        (release bytes)
                        bytes
                    |> refused

                let huge = Array.zeroCreate<byte>(16 * 1024 * 1024 + 1)

                CompanionPackInstaller.installZipBytes fixture.Root (release huge) huge
                |> refused
            testCaseAsync "download refuses HTTP and propagates offline errors"
            <| async {
                let mutable calls = 0

                let fetch _ (_: CancellationToken) =
                    calls <- calls + 1
                    Task.FromResult(Error "offline")

                let spec = release [||]

                let! insecure =
                    CompanionPackInstaller.installFromRelease
                        fetch
                        "/unused"
                        { spec with
                            ArchiveUri = Uri "http://example.invalid/pack.zip"
                        }
                        CancellationToken.None
                    |> Async.AwaitTask

                refused insecure
                Expect.equal calls 0 "HTTP never fetched"

                let! offline =
                    CompanionPackInstaller.installFromRelease fetch "/unused" spec CancellationToken.None
                    |> Async.AwaitTask

                Expect.equal offline (Error "offline") "offline gracefully refused"
            }
        ]


let private downloadTests =
    let makeClient send =
        new HttpClient(
            { new HttpMessageHandler() with
                override _.SendAsync(request, cancellation) =
                    send (request.RequestUri |> nonNull) cancellation
            }
        )

    let redirect location =
        let response = new HttpResponseMessage(HttpStatusCode.Found)
        response.Headers.Location <- Uri(location, UriKind.RelativeOrAbsolute)
        response

    let response length read =
        let stream =
            { new MemoryStream() with
                override _.CanSeek = false
                override _.ReadAsync(buffer: Memory<byte>, cancellation: CancellationToken) = read buffer cancellation
            }

        let content = new StreamContent(stream)
        content.Headers.ContentLength <- Option.toNullable length
        new HttpResponseMessage(HttpStatusCode.OK, Content = content)

    let uri =
        Uri "https://github.com/vauxe/galatea/releases/download/companions-v1/deepseek-v1.zip"

    testList
        "release downloads"
        [
            testCase "pinned releases preserve metadata and recommend by model before provider"
            <| fun () ->
                let catalog = CompanionReleaseCatalog.all

                let expected =
                    [
                        "claude",
                        "Claude",
                        3381333L,
                        "45e8ae253f6b8c076d06277287cfda72c74e406121308e978886cfc7d85ec0eb",
                        [ "claude"; "anthropic" ]
                        "deepseek",
                        "DeepSeek Whale-girl",
                        3291191L,
                        "ddec674b4d57ad29eab39c4d7621b454009a47e754cb6c5a8a387f6c7595ad26",
                        [ "deepseek" ]
                        "gemini",
                        "Gemini Cat-girl",
                        3666824L,
                        "328415420ac341d594bf44dbe6c004baad7b6b07a73bfc84472e57c54925d46f",
                        [ "gemini"; "google" ]
                        "glm",
                        "GLM Wolf-girl",
                        3143375L,
                        "234d9507369ed8f0174342e3e391825870bde50c05bbcdfccf53fa35f73a44b6",
                        [ "glm"; "zhipu"; "chatglm"; "bigmodel" ]
                        "gpt",
                        "GPT Dragon-girl",
                        3241445L,
                        "05d22ff3e2408746aefc907e3919c5eb07d942d6b014dca17e72c8908925e5cc",
                        [ "gpt"; "openai"; "chatgpt"; "o1-"; "o3-"; "o4-" ]
                        "grok",
                        "Grok",
                        3510993L,
                        "2041f841a6c58b6c922fa6f13e89a5ba4ae8e95a97eb3db587a46d04aefe7273",
                        [ "grok"; "xai"; "x-ai" ]
                        "kimi",
                        "Kimi",
                        3798993L,
                        "8c55ed201cb133dad6afc645febe9d29fc5131cdd6f8b3718b48de08b9cd166b",
                        [ "kimi"; "moonshot" ]
                        "qwen",
                        "Qwen",
                        3694052L,
                        "195ad3df1157d58cf03204c758cde1f8a1d69cad9b6ff24e1a46c0bc14737bc6",
                        [ "qwen"; "tongyi"; "dashscope" ]
                    ]

                Expect.equal
                    (catalog
                     |> List.map (fun spec -> spec.Id, spec.DisplayName, spec.Bytes, spec.Sha256, spec.ModelMatch))
                    expected
                    "eight pinned archives"

                for spec in catalog do
                    Expect.equal spec.Version "v1" "version"

                    Expect.equal
                        spec.ArchiveUri.AbsoluteUri
                        ("https://github.com/vauxe/galatea/releases/download/companions-v1/"
                         + spec.Id
                         + "-v1.zip")
                        "release download URL"

                    let author, license =
                        if spec.Id = "deepseek" then
                            "ZipZipPipe (original prototype: 上善无形)", "CC-BY-NC-SA-4.0"
                        else
                            "ZipZipPipe", "ZipZipPipe author sharing statement (BV1bARXBYEZz)"

                    Expect.equal (spec.Author, spec.License) (author, license) "release credit"

                for model, provider, expectedId in
                    [
                        Some "vendor/O3-mini", Some "anthropic", "gpt"
                        Some "GEMINI-3", Some "openai", "gemini"
                        Some "custom", Some "DashScope", "qwen"
                        None, Some "Moonshot", "kimi"
                        Some "unknown", None, "deepseek"
                    ] do
                    let resolved =
                        CompanionCatalog.resolveWith
                            (fun (spec: PackReleaseSpec) -> spec.Id)
                            _.ModelMatch
                            CompanionMode.Auto
                            model
                            provider
                            None
                            CompanionReleaseCatalog.all

                    Expect.equal (resolved |> Option.map _.Id) (Some expectedId) "release pattern matching"

            testCaseTask "HTTPS redirects stream progress and verify the digest before installing"
            <| fun () ->
                task {
                    use fixture = new PackFixture()
                    let bytes = packZip fixture ""
                    let progress = ResizeArray<CompanionDownloadProgress>()
                    let requests = ResizeArray<Uri>()
                    let spec = { release bytes with ArchiveUri = uri }
                    let root = Path.Combine(fixture.Root, "installed")

                    use client =
                        makeClient (fun requested _ ->
                            requests.Add requested

                            if requested = uri then
                                Task.FromResult(redirect "https://release-assets.githubusercontent.com/entry")
                            elif requested.AbsolutePath = "/entry" then
                                Task.FromResult(redirect "/archive")
                            else
                                let mutable offset = 0

                                response (Some spec.Bytes) (fun buffer _ ->
                                    let count = min 127 (min buffer.Length (bytes.Length - offset))
                                    bytes.AsMemory(offset, count).CopyTo buffer
                                    offset <- offset + count
                                    ValueTask<int>(count))
                                |> Task.FromResult)

                    let fetch url =
                        CompanionPackInstaller.downloadArchiveUsing client url progress.Add

                    let! installed =
                        CompanionPackInstaller.installFromRelease fetch root spec CancellationToken.None

                    Expect.equal (ok installed).Id spec.Id "validated ZIP installed"

                    Expect.equal
                        (requests |> Seq.map _.Host |> Seq.toList)
                        [
                            "github.com"
                            "release-assets.githubusercontent.com"
                            "release-assets.githubusercontent.com"
                        ]
                        "absolute and relative redirects"

                    let expectedBytes =
                        [
                            for loaded in 127..127 .. bytes.Length - 1 do
                                yield int64 loaded
                            yield spec.Bytes
                        ]

                    Expect.equal
                        (List.ofSeq progress)
                        (expectedBytes
                         |> List.map (fun count ->
                             {
                                 DownloadedBytes = count
                                 TotalBytes = Some spec.Bytes
                             }))
                        "one cumulative callback for each chunk"

                    let wrong =
                        { spec with
                            Sha256 = String.replicate 64 "0"
                        }

                    let! rejected =
                        CompanionPackInstaller.installFromRelease fetch root wrong CancellationToken.None

                    Expect.equal rejected (Error "Companion archive SHA-256 mismatch.") "mismatched bytes refused"
                }

            testCaseTask "redirects reject HTTP and stop after five HTTPS hops"
            <| fun () ->
                task {
                    for target, expectedCalls in
                        [ "http://release-assets.githubusercontent.com/pack.zip", 1; "/loop", 6 ] do
                        let mutable calls = 0

                        use client =
                            makeClient (fun _ _ ->
                                calls <- calls + 1
                                Task.FromResult(redirect target))

                        let! rejected =
                            CompanionPackInstaller.downloadArchiveUsing client uri ignore CancellationToken.None

                        refused rejected
                        Expect.equal calls expectedCalls "blocked before sending an unsafe or extra request"
                }

            testCaseTask "oversized responses are rejected from headers or at the first excess byte"
            <| fun () ->
                task {
                    let limit = 16L * 1024L * 1024L

                    for declared in [ Some(limit + 1L); None ] do
                        let mutable bytesRead = 0L

                        let mutable progress =
                            {
                                DownloadedBytes = 0L
                                TotalBytes = None
                            }

                        use client =
                            makeClient (fun _ _ ->
                                response declared (fun buffer _ ->
                                    bytesRead <- bytesRead + int64 buffer.Length
                                    ValueTask<int>(buffer.Length))
                                |> Task.FromResult)

                        let onProgress value = progress <- value

                        let! rejected =
                            CompanionPackInstaller.downloadArchiveUsing client uri onProgress CancellationToken.None

                        Expect.equal rejected (Error "Companion archive exceeds 16 MiB.") "size limit"
                        let expectedRead = if declared.IsSome then 0L else limit + 1L
                        Expect.equal bytesRead expectedRead "abort at the limit without draining the body"
                        Expect.equal progress.TotalBytes None "unknown length remains unknown"

                        Expect.equal
                            progress.DownloadedBytes
                            (if declared.IsSome then 0L else limit)
                            "reported accepted bytes"
                }

            testCaseTask "cancellation interrupts a pending streamed read"
            <| fun () ->
                task {
                    use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 10.)

                    let entered =
                        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                    use client =
                        makeClient (fun _ _ ->
                            response None (fun _ token ->
                                ValueTask<int>(
                                    task {
                                        entered.SetResult()
                                        do! Task.Delay(Timeout.Infinite, token)
                                        return 0
                                    }
                                ))
                            |> Task.FromResult)

                    let pending =
                        CompanionPackInstaller.downloadArchiveUsing client uri ignore cancellation.Token

                    do! entered.Task.WaitAsync(TimeSpan.FromSeconds 3.)
                    cancellation.Cancel()

                    try
                        let! _ = pending.WaitAsync(TimeSpan.FromSeconds 3.)
                        failtest "cancelled download returned a result"
                    with :? OperationCanceledException ->
                        Expect.isTrue pending.IsCanceled "the streaming task accepted cancellation"
                }
        ]

let tests =
    testList
        "companion packs/unit"
        [
            packTests
            downloadTests
            testList
                "installation recovery"
                [
                    testCase "bad update preserves installed pack and removes staging"
                    <| fun () ->
                        use fixture = new PackFixture()
                        let root = Path.Combine(fixture.Root, "installed")
                        let bytes = packZip fixture ""

                        let installed =
                            CompanionPackInstaller.installZipBytes root (release bytes) bytes |> ok

                        let original = File.ReadAllBytes installed.Poses[PoseSlot.Natural]

                        let marker = Path.Combine(fixture.Root, ".current")
                        File.WriteAllText(marker, "untrusted pointer")
                        let withPointer = packZip fixture ""
                        File.Delete marker

                        fixture.Manifest(
                            manifest.Replace("\"id\":\"deepseek\"", "\"id\":\"claude\"", StringComparison.Ordinal)
                        )

                        let mismatchedId = packZip fixture ""

                        for invalid, error in
                            [
                                mismatchedId, "Archive character ID does not match its release."
                                withPointer, "Companion archives cannot contain an installed revision pointer."
                            ] do
                            Expect.equal
                                (CompanionPackInstaller.installZipBytes root (release invalid) invalid)
                                (Error error)
                                "invalid update refused before publication"

                            Expect.equal
                                (CompanionPack.load CancellationToken.None (Path.Combine(root, "deepseek")) |> ok)
                                installed
                                "the previous revision is still active"

                            Expect.isEmpty (Directory.GetDirectories(root, ".stage-*")) "no staging remnants"

                            Expect.sequenceEqual
                                (Directory.GetDirectories(root, ".pack-*"))
                                [ installed.RootDirectory ]
                                "invalid updates never publish a version"

                        Expect.equal
                            (File.ReadAllBytes installed.Poses[PoseSlot.Natural])
                            original
                            "original asset bytes are retained"
                    testCaseAsync "HTTPS fetch installs verified bytes and forwards cancellation token"
                    <| async {
                        use fixture = new PackFixture()
                        use cancellation = new CancellationTokenSource()
                        let bytes = packZip fixture ""
                        let spec = release bytes

                        let fetch uri token =
                            Expect.equal uri spec.ArchiveUri "pinned release URI"
                            Expect.equal token cancellation.Token "caller owns cancellation"
                            Task.FromResult(Ok bytes)

                        let! installed =
                            CompanionPackInstaller.installFromRelease
                                fetch
                                (Path.Combine(fixture.Root, "installed"))
                                spec
                                cancellation.Token
                            |> Async.AwaitTask

                        Expect.equal (ok installed).Id "deepseek" "download installed"
                    }
                    testCase "installer refuses malformed root paths as an expected error"
                    <| fun () ->
                        let bytes = [| 1uy |]

                        CompanionPackInstaller.installZipBytes "/tmp/\u0000" (release bytes) bytes
                        |> refused
                ]
        ]
