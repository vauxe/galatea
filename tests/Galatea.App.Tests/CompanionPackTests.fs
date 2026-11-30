module Galatea.App.CompanionPackTests

open System
open System.Buffers.Binary
open System.IO
open System.IO.Compression
open System.Numerics
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open SkiaSharp
open Galatea.Avatar
open Galatea.Terminal

open Galatea.App.CompanionPackFixture

let private packTests =
    testList
        "packs"
        [ testCase "PNG decode converts a linear ICC profile to premultiplied sRGB bytes"
          <| fun () ->
              use linear = SKColorSpace.CreateSrgbLinear()

              use source =
                  new SKBitmap(SKImageInfo(1, 1, SKColorType.Rgba8888, SKAlphaType.Premul, linear))

              let pixels = source.GetPixelSpan()
              pixels[0] <- 64uy
              pixels[3] <- 255uy
              use image = SKImage.FromBitmap source
              use encoded = image.Encode(SKEncodedImageFormat.Png, 100)
              use codec = SKCodec.Create encoded
              Expect.isFalse codec.Info.ColorSpace.IsSrgb "the fixture PNG carries its linear profile"
              use decoded = CompanionValidation.decodePng (encoded.ToArray()) |> ok
              Expect.isTrue decoded.ColorSpace.IsSrgb "decoded data is tagged sRGB"
              Expect.equal decoded.AlphaType SKAlphaType.Premul "decoded data is premultiplied"
              Expect.equal (decoded.GetPixelSpan()[0]) 137uy "linear red 64 encodes as sRGB red 137"
          testCase "options strict JSON round trip"
          <| fun () ->
              for mode in
                  [ CompanionMode.Auto
                    CompanionMode.Off
                    CompanionMode.Character "whale_2-girl" ] do
                  for display in CellDisplay.Ordered do
                      let options =
                          { CompanionOptions.defaults with
                              Mode = mode
                              Display = display
                              Emotes = false }

                      Expect.equal
                          (CompanionOptions.toJson options |> CompanionOptions.tryParse |> ok)
                          options
                          "preferences round trip"

              use empty = JsonDocument.Parse "{}"
              Expect.equal (CompanionOptions.tryParse empty.RootElement |> ok) CompanionOptions.defaults "defaults"
          testList
              "invalid preferences"
              [ for text in
                    [ "{\"extra\":true}"
                      "{\"mode\":\"../escape\"}"
                      "{\"mode\":\"A\"}"
                      "{\"display\":\"bad\"}"
                      "{\"emotes\":null}"
                      "{\"emotes\":false,\"emotes\":true}"
                      "[]" ] do
                    testCase text
                    <| fun () ->
                        use document = JsonDocument.Parse text
                        CompanionOptions.tryParse document.RootElement |> refused ]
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
              [ for name, before, after in
                    [ "schema", "\"schema_version\":1", "\"schema_version\":2"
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
                      "unknown face property", "\"rotation_deg\":0", "\"rotation_deg\":0,\"extra\":0" ] do
                    testCase name
                    <| fun () ->
                        use fixture = new PackFixture()
                        fixture.Manifest(manifest.Replace(before, after, StringComparison.Ordinal))
                        CompanionPack.load fixture.Root |> refused ]
          testCase "missing empty oversized files and symbolic links are rejected"
          <| fun () ->
              use fixture = new PackFixture()
              let license = Path.Combine(fixture.Root, "LICENSE.txt")
              File.Delete license
              CompanionPack.load fixture.Root |> refused
              File.WriteAllText(license, "")
              CompanionPack.load fixture.Root |> refused
              File.WriteAllText(license, "license")
              let pose = Path.Combine(fixture.Root, "pose.png")
              File.Delete pose
              File.CreateSymbolicLink(pose, Path.Combine(fixture.Root, "green.png")) |> ignore
              CompanionPack.load fixture.Root |> refused
              File.Delete pose
              File.WriteAllBytes(pose, Array.zeroCreate (8 * 1024 * 1024 + 1))
              CompanionPack.load fixture.Root |> refused
              fixture.Manifest(String.replicate 65537 " ")
              CompanionPack.load fixture.Root |> refused
          testCase "relative directories and symbolic link roots are refused"
          <| fun () ->
              CompanionPack.load "relative" |> refused
              use fixture = new PackFixture()
              let link = fixture.Root + "-link"

              try
                  Directory.CreateSymbolicLink(link, fixture.Root) |> ignore
                  CompanionPack.load link |> refused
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
                      File.Copy(file, Path.Combine(candidate, Path.GetFileName file |> nonNull))

                  Expect.equal (CompanionPack.load candidate) (Error "Invalid companion ID.") id

                  Expect.equal
                      (CompanionCatalog.discover root)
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
              Expect.equal (CompanionCatalog.discover (Path.Combine(root, "missing"))) ([], []) "no installation"
              let pack = fixture.Load()

              let other =
                  { pack with
                      Id = "claude"
                      ModelMatch = [ "anthropic"; "claude" ] }

              let broken = Path.Combine(root, "broken")
              Directory.CreateDirectory broken |> ignore
              let bytes = packZip fixture ""

              let installed =
                  CompanionPackInstaller.installZipBytes root (release bytes) bytes |> ok

              let packs, errors = CompanionCatalog.discover root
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
              [ for prefix in [ ""; "deepseek/" ] do
                    testCase (if prefix = "" then "root" else "single folder")
                    <| fun () ->
                        use fixture = new PackFixture()
                        let bytes = packZip fixture prefix
                        let spec = release bytes
                        let root = Path.Combine(fixture.Root, "installed")
                        let pack = CompanionPackInstaller.installZipBytes root spec bytes |> ok
                        Expect.equal pack.RootDirectory (Path.Combine(root, "deepseek")) "published paths"
                        let replaced = CompanionPackInstaller.installZipBytes root spec bytes |> ok
                        Expect.isTrue (File.Exists replaced.LicensePath) "replacement remains valid"
                        Expect.equal (Directory.GetDirectories root |> Array.length) 1 "staging and backup removed" ]
          testCase "pinned digest is validated before attempting ZIP parsing"
          <| fun () ->
              let bytes = [| 1uy; 2uy |]

              let spec =
                  { release bytes with
                      Sha256 = String.replicate 64 "0" }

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
              [ for asset in [ "pose.png"; "green.png"; "overlay.png" ] do
                    testCase asset
                    <| fun () ->
                        use fixture = new PackFixture()
                        writePng (Path.Combine(fixture.Root, "overlay.png")) 8 8 SKColors.White false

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

                        CompanionPack.load fixture.Root |> refused
                        let invalid = packZip fixture ""
                        CompanionPackInstaller.installZipBytes root (release invalid) invalid |> refused
                        let retained = CompanionPack.load installed.RootDirectory |> ok
                        Expect.equal retained.AssetRevision installed.AssetRevision "working pack remains active"
                        Expect.equal (Directory.GetDirectories root |> Array.length) 1 "invalid staging removed" ]

          testCase "PNG decoding rejects incomplete streams and dimensions outside the asset limit"
          <| fun () ->
              use fixture = new PackFixture()
              let pose = Path.Combine(fixture.Root, "pose.png")
              let original = File.ReadAllBytes pose
              File.WriteAllBytes(pose, original[..40])
              CompanionPack.load fixture.Root |> refused

              for width, height in [ 4097, 1; 1, 4097 ] do
                  writePng pose width height SKColors.White false
                  CompanionPack.load fixture.Root |> refused

              writePng pose 4096 1 SKColors.White false
              fixture.Load() |> ignore

          testList
              "post-swap validation rollback"
              [ for nested in [ false; true ] do
                    testCase (if nested then "nested pack" else "root pack")
                    <| fun () ->
                        use fixture = new PackFixture()
                        let root = Path.Combine(fixture.Root, "installed")
                        let bytes = packZip fixture ""

                        let installed =
                            CompanionPackInstaller.installZipBytes root (release bytes) bytes |> ok

                        writePng (Path.Combine(fixture.Root, "pose.png")) 32 48 SKColors.Magenta true

                        for throws in [ false; true ] do
                            let staging = Path.Combine(root, ".stage-test")

                            let source =
                                if nested then
                                    Path.Combine(staging, "deepseek")
                                else
                                    staging

                            Directory.CreateDirectory source |> ignore

                            for file in Directory.GetFiles fixture.Root do
                                File.Copy(file, Path.Combine(source, Path.GetFileName file |> nonNull))

                            let validate destination =
                                Expect.equal destination installed.RootDirectory "validation uses final paths"
                                let backup = CompanionPack.load source |> ok

                                Expect.equal
                                    backup.AssetRevision
                                    installed.AssetRevision
                                    "backup intact until validation"

                                if throws then
                                    raise (IOException "post-swap read failed")
                                else
                                    File.WriteAllBytes(Path.Combine(destination, "pose.png"), [| 1uy |])
                                    CompanionPack.load destination

                            CompanionPackInstaller.publishValidated staging source installed.RootDirectory validate
                            |> refused

                            let restored = CompanionPack.load installed.RootDirectory |> ok
                            Expect.equal restored.AssetRevision installed.AssetRevision "previous pack restored"
                            Expect.isFalse (Directory.Exists staging) "failed new pack removed" ]

          testCase "validated install succeeds when the old backup cannot be removed"
          <| fun () ->
              use fixture = new PackFixture()
              let root = Path.Combine(fixture.Root, "installed")
              let bytes = packZip fixture ""

              let installed =
                  CompanionPackInstaller.installZipBytes root (release bytes) bytes |> ok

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

                  writePng (Path.Combine(fixture.Root, "pose.png")) 32 48 SKColors.Magenta true
                  let updated = packZip fixture ""

                  let active =
                      CompanionPackInstaller.installZipBytes root (release updated) updated |> ok

                  Expect.notEqual active.AssetRevision installed.AssetRevision "new artwork committed"

                  Expect.equal
                      (fixture.Load()).AssetRevision
                      active.AssetRevision
                      "reported success matches active pack"

                  Expect.isNonEmpty
                      (Directory.GetDirectories(root, ".stage-*"))
                      "unremovable backup retained for cleanup"
              finally
                  for directory in Directory.GetDirectories(root, "blocked", SearchOption.AllDirectories) do
                      File.SetUnixFileMode(directory, permissions)

          testList
              "unsafe archive"
              [ for name, attributes in
                    [ "../escape", None
                      "/absolute", None
                      "a\\b", None
                      "C:/drive", None
                      "link", Some(0xA000 <<< 16) ] do
                    testCase name
                    <| fun () ->
                        use fixture = new PackFixture()
                        let bytes = zipFiles [ name, [| 1uy |], attributes ]
                        let root = Path.Combine(fixture.Root, "installed")
                        CompanionPackInstaller.installZipBytes root (release bytes) bytes |> refused
                        Expect.isEmpty (Directory.GetFileSystemEntries root) "error removes staging" ]
          testCase "archive entry and inflation budgets are enforced"
          <| fun () ->
              use fixture = new PackFixture()

              for bytes in
                  [ zipFiles [ for i in 0..128 -> string i, [||], None ]
                    zipFiles [ "bomb", Array.zeroCreate (32 * 1024 * 1024 + 1), None ] ] do
                  CompanionPackInstaller.installZipBytes (Path.Combine(fixture.Root, "installed")) (release bytes) bytes
                  |> refused

              let huge = Array.zeroCreate<byte> (16 * 1024 * 1024 + 1)

              CompanionPackInstaller.installZipBytes fixture.Root (release huge) huge
              |> refused
          testCase "release ID mismatch leaves existing installation intact"
          <| fun () ->
              use fixture = new PackFixture()
              let bytes = packZip fixture ""
              let spec = { release bytes with Id = "claude" }

              CompanionPackInstaller.installZipBytes (Path.Combine(fixture.Root, "installed")) spec bytes
              |> refused

              Expect.isTrue (File.Exists(Path.Combine(fixture.Root, "pack.json"))) "source intact"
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
                          ArchiveUri = Uri "http://example.invalid/pack.zip" }
                      CancellationToken.None
                  |> Async.AwaitTask

              refused insecure
              Expect.equal calls 0 "HTTP never fetched"

              let! offline =
                  CompanionPackInstaller.installFromRelease fetch "/unused" spec CancellationToken.None
                  |> Async.AwaitTask

              Expect.equal offline (Error "offline") "offline gracefully refused"
          } ]


let tests =
    testList
        "companion packs/unit"
        [ packTests
          testList
              "installation recovery"
              [ testCase "bad update preserves installed pack and removes staging"
                <| fun () ->
                    use fixture = new PackFixture()
                    let root = Path.Combine(fixture.Root, "installed")
                    let bytes = packZip fixture ""

                    let installed =
                        CompanionPackInstaller.installZipBytes root (release bytes) bytes |> ok

                    let original = File.ReadAllBytes installed.Poses[PoseSlot.Natural]

                    fixture.Manifest(
                        manifest.Replace("\"id\":\"deepseek\"", "\"id\":\"claude\"", StringComparison.Ordinal)
                    )

                    let invalid = packZip fixture ""
                    CompanionPackInstaller.installZipBytes root (release invalid) invalid |> refused

                    Expect.sequenceEqual
                        (File.ReadAllBytes installed.Poses[PoseSlot.Natural])
                        original
                        "original installation retained"

                    Expect.equal (Directory.GetDirectories root |> Array.length) 1 "no staging remnants"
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
                    |> refused ] ]
