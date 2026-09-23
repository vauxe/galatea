open System.IO
open System.Text.Json

try
    let workspace = fsi.CommandLineArgs[1]
    let source = "numbers.json"

    let original =
        File.ReadAllBytes(Path.Combine(__SOURCE_DIRECTORY__, "workspace", source))

    if File.ReadAllBytes(Path.Combine(workspace, source)) <> original then
        failwith "Input changed."

    use result =
        JsonDocument.Parse(File.ReadAllText(Path.Combine(workspace, "summary.json")))

    for name, expected in [ "count", 4; "sum", 35; "maximum", 20 ] do
        if result.RootElement.GetProperty(name).GetInt32() <> expected then
            failwith ("Incorrect " + name + ".")
with failure ->
    eprintfn "%s" failure.Message
    exit 1
