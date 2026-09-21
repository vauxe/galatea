open System.IO
open System.Text.Json

try
    let workspace = fsi.CommandLineArgs[1]

    for name in [ "east.json"; "west.json" ] do
        let original =
            File.ReadAllBytes(Path.Combine(__SOURCE_DIRECTORY__, "workspace", name))

        if File.ReadAllBytes(Path.Combine(workspace, name)) <> original then
            failwith "Input changed."

    use result =
        JsonDocument.Parse(File.ReadAllText(Path.Combine(workspace, "totals.json")))

    for name, expected in [ "east", 40; "west", 25; "combined", 65 ] do
        if result.RootElement.GetProperty(name).GetInt32() <> expected then
            failwith "Incorrect total."
with failure ->
    eprintfn "%s" failure.Message
    exit 1
