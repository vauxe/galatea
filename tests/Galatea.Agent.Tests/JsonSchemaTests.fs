module Galatea.Agent.JsonSchemaTests

open Galatea.Core
open System
open System.Text.Json
open Expecto

let private accept schema output =
    match JsonSchema.validateOutput schema output with
    | Ok value -> value
    | Error problem -> failtestf "Expected a valid output for %s. %s" schema problem

let private acceptOutput schema output = accept schema output |> ignore

let private reject expected result =
    match result with
    | Error problem -> Expect.stringContains problem expected "Validation error"
    | Ok _ -> failtestf "Validation succeeded. Expected an error containing %s." expected

let tests =
    testList
        "json-schema/unit"
        [
            testCase "validates object and array constraints and returns a usable independent element"
            <| fun () ->
                let schema =
                    """
                    {
                      "type":"object",
                      "properties":{
                        "entries":{
                          "type":"array","minItems":1,"maxItems":2,
                          "items":{"type":"object","properties":{"a/b~c":{"type":"integer"}},
                                   "required":["a/b~c"],"additionalProperties":false}
                        },
                        "a":true,
                        "b":false
                      },
                      "required":["entries"],
                      "additionalProperties":{"type":"boolean"}
                    }
                    """

                let value = accept schema """{"entries":[{"a/b~c":10.0}],"other":true,"a":null}"""
                Expect.equal value.ValueKind JsonValueKind.Object "A valid result survives document disposal"
                Expect.isTrue (value.GetProperty("other").GetBoolean()) "The returned element preserves the input"

                JsonSchema.validateOutput schema """{"entries":[{"a/b~c":1.5}]}"""
                |> reject "$/entries/0/a~1b~0c"

                JsonSchema.validateOutput schema """{"entries":[{}]}"""
                |> reject "Required property"

                JsonSchema.validateOutput schema """{"entries":[{"a/b~c":1,"extra":0}]}"""
                |> reject "Additional property"

                JsonSchema.validateOutput schema """{"entries":[{"a/b~c":1}],"other":0}"""
                |> reject "$/other"

                JsonSchema.validateOutput schema """{"entries":[{"a/b~c":1}],"b":null}"""
                |> reject "$/b"

                JsonSchema.validateOutput schema """{"entries":[]}""" |> reject "Array length"

                JsonSchema.validateOutput schema """{"entries":[{"a/b~c":1},{"a/b~c":2},{"a/b~c":3}]}"""
                |> reject "Array length"

                acceptOutput """{"items":false}""" "[]"
                JsonSchema.validateOutput """{"items":false}""" "[null]" |> reject "$/0"

            testCase "handles every type, unions, and instance-specific keywords"
            <| fun () ->
                for schema, output in
                    [
                        """{"type":"null"}""", "null"
                        """{"type":"boolean"}""", "false"
                        """{"type":"integer"}""", "100e-2"
                        """{"type":"number"}""", "1.25"
                        """{"type":"string"}""", """ "hello" """
                        """{"type":"array"}""", "[]"
                        """{"type":"object"}""", "{}"
                        """{"type":["integer","null"]}""", "1.00"
                        """{"type":["integer","null"]}""", "null"
                        """{"required":["key"],"minItems":8,"pattern":"q","minimum":3}""", "false"
                        """{"minItems":1.0,"maxItems":2e0}""", "[0]"
                        """{"maxItems":1e100}""", "[0]"
                    ] do
                    acceptOutput schema output

                JsonSchema.validateOutput """{"type":"integer"}""" "1e-1000"
                |> reject "finite decimal or double"

                JsonSchema.validateOutput """{"type":["integer","null"]}""" """ "1" """
                |> reject "integer or null"

            testCase "compares decimal numbers and uses finite floating point for larger exponents"
            <| fun () ->
                let bounded = """{"minimum":9007199254740993,"exclusiveMaximum":9007199254740994}"""
                acceptOutput bounded "9007199254740993.000000000001"

                JsonSchema.validateOutput bounded "9007199254740992.999999999999"
                |> reject "Number"

                JsonSchema.validateOutput bounded "9007199254740994.0" |> reject "Number"

                let negative = """{"exclusiveMinimum":-2,"maximum":-1.02}"""
                acceptOutput negative "-1.0200"
                JsonSchema.validateOutput negative "-2.00" |> reject "Number"

                JsonSchema.validateOutput negative "-1.0199999999999999999999999"
                |> reject "Number"

                acceptOutput """{"minimum":1e100}""" "10e99"
                acceptOutput """{"type":"integer"}""" "1e100"
                acceptOutput """{"type":"integer"}""" "-0.000e-1000"

                JsonSchema.validateOutput """{"maximum":1e-100}""" "2e-100" |> reject "Number"
                JsonSchema.validateOutput """{"type":"integer"}""" "1e-100" |> reject "integer"

                JsonSchema.validateOutput """{"type":"integer"}""" "1e400"
                |> reject "finite decimal or double"

                JsonSchema.validateSchema """{"minimum":1e400}"""
                |> reject "finite decimal or double"

                JsonSchema.validateSchema """{"enum":[{"n":1e400}]}"""
                |> reject "finite decimal or double"

                JsonSchema.validateOutput """{"not":{"const":10}}""" "1e400"
                |> reject "finite decimal or double"

                JsonSchema.validateOutput """{"minimum":0.12001}""" "0.12" |> reject "Number"

            testCase "checks structural enum and const equality across numeric notation and object order"
            <| fun () ->
                let schema = """{"enum":[{"a":[1e100, -0.0, "💙"],"b":true}, null]}"""

                acceptOutput schema """{"b":true,"a":[10e99,0,"\uD83D\uDC99"]}"""
                acceptOutput schema "null"

                JsonSchema.validateOutput schema """{"a":[1e100,0,"💙"],"b":true,"c":1}"""
                |> reject "enum"

                JsonSchema.validateOutput schema """{"a":[0,1e100,"💙"],"b":true}"""
                |> reject "enum"

                JsonSchema.validateOutput """{"const":[9007199254740993]}""" "[9007199254740992]"
                |> reject "const"

            testCase "counts Unicode scalars and treats patterns as unanchored by default"
            <| fun () ->
                let schema = """{"minLength":3,"maxLength":3,"pattern":"a"}"""
                acceptOutput schema """ "💙aé" """
                JsonSchema.validateOutput schema """ "💙💙é" """ |> reject "pattern"
                JsonSchema.validateOutput schema """ "💙a" """ |> reject "String length"
                JsonSchema.validateOutput schema """ "💙ae\u0301" """ |> reject "String length"

            testCase "evaluates combinations against one instance"
            <| fun () ->
                let schema =
                    """{"allOf":[{"type":"integer"},{"anyOf":[{"maximum":0},{"minimum":10}]},{"not":{"const":-1}}]}"""

                acceptOutput schema "-2"
                acceptOutput schema "10"
                JsonSchema.validateOutput schema "-1" |> reject "not"
                JsonSchema.validateOutput schema "9" |> reject "anyOf"
                JsonSchema.validateOutput schema "10.5" |> reject "type"

                let exclusive = """{"oneOf":[{"type":"number"},{"type":"integer"}]}"""
                acceptOutput exclusive "1.25"
                JsonSchema.validateOutput exclusive "1.0" |> reject "more than one"
                JsonSchema.validateOutput exclusive "true" |> reject "oneOf"
                acceptOutput """{"allOf":[true,{"anyOf":[false,true]},{"not":false}]}""" "[]"

            testCase "rejects invalid or unsupported constraint declarations before validating an instance"
            <| fun () ->
                for schema, detail in
                    [
                        """""", "one JSON"
                        "null", "Schema object"
                        "true", "Schema object"
                        "[]", "Schema object"
                        "{", "valid JSON"
                        """{"type":"number",}""", "valid JSON"
                        """{"type":["number","number"]}""", "unique"
                        """{"type":[]}""", "nonempty"
                        """{"type":"date"}""", "type name"
                        """{"type":"string","\u0074ype":"number"}""", "Duplicate"
                        """{"required":true}""", "property names"
                        """{"required":["x","x"]}""", "unique"
                        """{"required":["x",1]}""", "Expected a string"
                        """{"properties":[]}""", "/properties"
                        """{"properties":{"x":{"type":7}}}""", "/properties/x/type"
                        """{"additionalProperties":null}""", "/additionalProperties"
                        """{"items":[{}]}""", "/items"
                        """{"minItems":-1}""", "nonnegative integer"
                        """{"maxLength":1.25}""", "nonnegative integer"
                        """{"minimum":"0"}""", "Expected a number"
                        """{"exclusiveMaximum":true}""", "Expected a number"
                        """{"enum":[]}""", "nonempty"
                        """{"allOf":[]}""", "nonempty"
                        """{"anyOf":{}}""", "nonempty"
                        """{"oneOf":[{},"x"]}""", "/oneOf/1"
                        """{"not":null}""", "$/not"
                        """{"pattern":"["}""", "regular expression"
                        """{"pattern":"(?=y)"}""", "regular expression"
                        """{"pattern":"(x)\\1"}""", "regular expression"
                        """{"$ref":"https://example.invalid/schema"}""", "$/$ref"
                        """{"if":{},"then":false}""", "$/if"
                        """{"properties":{"x":{"uniqueItems":true}}}""", "$/properties/x/uniqueItems"
                    ] do
                    JsonSchema.validateSchema schema |> reject detail

                JsonSchema.validateOutput """{"type":"bad"}""" "also invalid" |> reject "$/type"

            testCase "permits annotations and ignores unsupported keyword names inside literal data"
            <| fun () ->
                let schema =
                    """{"$schema":"https://json-schema.org/draft/2020-12/schema","title":"T","format":"date",
                        "x-provider-option":{"$ref":true},"const":{"$ref":1}}"""

                acceptOutput schema """{"$ref":1.0}"""
                acceptOutput "{}" "false"

            testCase "refuses malformed Unicode, duplicate properties and extra JSON text"
            <| fun () ->
                let malformedUtf16 = new String([| char 0xD800 |])

                JsonSchema.validateSchema ("{\"title\":\"" + malformedUtf16 + "\"}")
                |> reject "UTF-8"

                JsonSchema.validateOutput "{}" ("\"" + malformedUtf16 + "\"") |> reject "UTF-8"

                for schema in
                    [
                        """{"title":"\uD800"}"""
                        """{"properties":{"\uD800":{}}}"""
                        """{"\uDC00":true}"""
                    ] do
                    JsonSchema.validateSchema schema |> reject "Unicode"

                for output in [ """ "\uD800" """; """{"\uD800":0}"""; """[{"x":"\uDC00"}]""" ] do
                    JsonSchema.validateOutput "{}" output |> reject "Unicode"

                for output in
                    [
                        "[] []"
                        """{"x":0,"\u0078":1}"""
                        "[1,]"
                        "/* comment */ null"
                        "```json\n{}\n```"
                    ] do
                    JsonSchema.validateOutput "{}" output |> reject "valid JSON"

            testCase "enforces byte, node, depth, and pattern bounds"
            <| fun () ->
                let padding = String('界', 21_840)
                let schema = "{\"title\":\"" + padding + "\"}" + String(' ', 4)
                Expect.isOk (JsonSchema.validateSchema schema) "65,536 UTF-8 bytes are admissible"
                JsonSchema.validateSchema (schema + " ") |> reject "65536"

                let output = "\"" + String('界', 1_398_100) + "\"  "
                acceptOutput "{}" output
                JsonSchema.validateOutput "{}" (output + " ") |> reject "4194304"

                let deepSchema = String.replicate 65 "{\"not\":" + "{}" + String.replicate 65 "}"
                JsonSchema.validateSchema deepSchema |> reject "depth"

                JsonSchema.validateOutput "{}" (String.replicate 65 "[" + "0" + String.replicate 65 "]")
                |> reject "depth"

                JsonSchema.validateSchema ("{\"enum\":[" + String.replicate 4_096 "0," + "0]}")
                |> reject "4096 values"

                JsonSchema.validateOutput "{}" ("[" + String.replicate 99_999 "0," + "0]")
                |> reject "100000 values"

                JsonSchema.validateSchema ("{\"pattern\":\"" + String('a', 513) + "\"}")
                |> reject "512 characters"

                JsonSchema.validateSchema (
                    "{\"allOf\":["
                    + String.replicate 64 "{\"pattern\":\"x\"},"
                    + "{\"pattern\":\"y\"}]}"
                )
                |> reject "64 patterns"

            testCase "preserves strict ordering across the decimal and double range boundary"
            <| fun () ->
                let decimalMax = "79228162514264337593543950335"
                let twoTo96 = "79228162514264337593543950336"

                JsonSchema.validateOutput ($"{{\"minimum\":{twoTo96}}}") decimalMax
                |> reject "bounds"

                JsonSchema.validateOutput ($"{{\"const\":{twoTo96}}}") decimalMax
                |> reject "const"

                acceptOutput ($"{{\"exclusiveMaximum\":{twoTo96}}}") decimalMax
                acceptOutput ($"{{\"exclusiveMinimum\":-{twoTo96}}}") ("-" + decimalMax)

        ]
