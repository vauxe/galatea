open System.IO
open System.Text.Json

try
    let workspace = fsi.CommandLineArgs[1]

    for source in [ "east.json"; "west.json" ] do
        let original =
            File.ReadAllBytes(Path.Combine(__SOURCE_DIRECTORY__, "workspace", source))

        if File.ReadAllBytes(Path.Combine(workspace, source)) <> original then
            failwith (source + " changed.")

    for source, expected in [ "east", 25; "west", 18 ] do
        use child =
            JsonDocument.Parse(File.ReadAllText(Path.Combine(workspace, source + ".total.json")))

        if
            child.RootElement.GetProperty("source").GetString() <> source
            || child.RootElement.GetProperty("sum").GetInt32() <> expected
        then
            failwith ("Incorrect " + source + " child artifact.")

    use combined =
        JsonDocument.Parse(File.ReadAllText(Path.Combine(workspace, "combined.json")))

    for name, expected in [ "east", 25; "west", 18; "total", 43 ] do
        if combined.RootElement.GetProperty(name).GetInt32() <> expected then
            failwith ("Incorrect " + name + " total.")
with failure ->
    eprintfn "%s" failure.Message
    exit 1
