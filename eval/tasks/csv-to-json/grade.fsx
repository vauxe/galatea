open System.IO
open System.Text.Json

try
    let workspace = fsi.CommandLineArgs[1]

    let original =
        File.ReadAllBytes(Path.Combine(__SOURCE_DIRECTORY__, "workspace", "people.csv"))

    if File.ReadAllBytes(Path.Combine(workspace, "people.csv")) <> original then
        failwith "Input changed."

    use result =
        JsonDocument.Parse(File.ReadAllText(Path.Combine(workspace, "people.json")))

    let rows = result.RootElement.EnumerateArray() |> Seq.toArray
    let expected = [| "张三", 28; "Alice", 31 |]

    if rows.Length <> expected.Length then
        failwith "Wrong row count."

    for row, (name, age) in Array.zip rows expected do
        if
            row.GetProperty("name").GetString() <> name
            || row.GetProperty("age").GetInt32() <> age
        then
            failwith "Incorrect row."
with failure ->
    eprintfn "%s" failure.Message
    exit 1
