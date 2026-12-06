module Galatea.Build.DocChecksTests

open Expecto
open Galatea.Build.DocChecks

let tests =
    testList
        "unit.doc checks"
        [
            testCase "empty headings and link destinations are tolerated" (fun () ->
                let docs =
                    [
                        "README.md", "#\n\n## Title\n\n[empty]() [ref][empty] [ok](#title)\n\n[empty]: <>"
                    ]

                let result = checkFiles docs ((=) "README.md")
                Expect.isEmpty result.Failures "empty heading and destinations do not cause a failure"
                Expect.equal result.LinksChecked 1 "only the non-empty destination is checked")
            testCase "percent-encoded local filenames resolve after decoding" (fun () ->
                let docs = [ "README.md", "[Guide](docs/a%20b.md)"; "docs/a b.md", "# Guide" ]
                let existing = set [ "README.md"; "docs/a b.md" ]
                let result = checkFiles docs existing.Contains
                Expect.isEmpty result.Failures "encoded spaces resolve to the real filename"
                Expect.equal result.LinksChecked 1 "the local link was checked")
            testCase "percent-encoded Unicode anchors match heading text" (fun () ->
                let docs = [ "README.md", "# Café\n[Coffee](#caf%C3%A9)" ]
                let result = checkFiles docs ((=) "README.md")
                Expect.isEmpty result.Failures "the anchor is decoded as UTF-8"
                Expect.equal result.LinksChecked 1 "the anchor was checked")
            testCase "percent-encoded parent traversal cannot escape the repository" (fun () ->
                let docs = [ "README.md", "[Escape](%2e%2e/outside.md)" ]
                let result = checkFiles docs (fun _ -> true)

                Expect.equal
                    result.Failures
                    [| "README.md:1: broken link target '%2e%2e/outside.md'." |]
                    "decoding precedes traversal rejection")
            testCase "malformed percent sequences are safe broken links" (fun () ->
                for target in [ "bad%.md"; "bad%2.md"; "bad%GG.md" ] do
                    let result = checkFiles [ "README.md", $"[Bad]({target})" ] ((=) "README.md")
                    Expect.hasLength result.Failures 1 "malformed encoding does not crash the checker")
            testCase "autolink heading text contributes to its anchor" (fun () ->
                let docs = [ "README.md", "# <https://example.com>\n[Heading](#httpsexamplecom)" ]
                let result = checkFiles docs ((=) "README.md")
                Expect.isEmpty result.Failures "autolink URL is included in heading text"
                Expect.equal result.LinksChecked 1 "external autolink is skipped")
            testCase "inline code and fenced examples do not contain links" (fun () ->
                let docs =
                    [
                        "README.md",
                        "# Title\n`[one](missing.md)` and `` `[two](missing.md)` ``\n~~~md\n[three][bad]\n[bad]: missing.md\n~~~\n[ok](#title)"
                    ]

                let result = checkFiles docs ((=) "README.md")
                Expect.isEmpty result.Failures "code links are excluded by the AST"
                Expect.equal result.LinksChecked 1 "only prose link is counted")
            testCase "reference definitions and angle destinations use parsed URLs and source lines" (fun () ->
                let docs =
                    [
                        "README.md",
                        "# Title\n[ok](<README.md#title>)\n[good][id]\n[bad][missing]\n\n[id]: <README.md#title>\n[missing]: missing.md"
                    ]

                let result = checkFiles docs ((=) "README.md")
                Expect.equal result.LinksChecked 3 "definitions are checked once"

                Expect.equal
                    result.Failures
                    [| "README.md:7: broken link target 'missing.md'." |]
                    "definition line is 1-based")
            testCase "formatted headings and repeated anchors retain GitHub suffixes" (fun () ->
                let docs =
                    [
                        "README.md",
                        "# **Notes** and `API`\n# **Notes** and `API`\n# **Notes** and `API`\n[ok](#notes-and-api-2)\n[bad](#notes-and-api-3)"
                    ]

                let result = checkFiles docs ((=) "README.md")

                Expect.equal
                    result.Failures
                    [| "README.md:5: missing anchor '#notes-and-api-3' in 'README.md'." |]
                    "duplicate headings and inline source lines")
            testCase "fence info beginning with another marker does not invert prose" (fun () ->
                for opener, closer in [ "```~", "```"; "~~~`", "~~~" ] do
                    let docs =
                        [
                            "README.md",
                            $"# Title\n{opener}\n# Hidden\n[ignored](missing.md)\n{closer}\n[checked](#hidden)"
                        ]

                    let result = checkFiles docs ((=) "README.md")
                    Expect.equal result.LinksChecked 1 "only the link after the closing fence is prose"

                    Expect.equal
                        result.Failures
                        [| "README.md:6: missing anchor '#hidden' in 'README.md'." |]
                        "code headings remain excluded")
            testCase "long and tilde fences share link and heading exclusion" (fun () ->
                let docs =
                    [
                        "README.md",
                        "# Title\n~~~~markdown\n# Hidden\n[bad](missing.md)\n~~~\n[bad](missing.md)\n~~~~\n````markdown\n```\n[bad](missing.md)\n````\n[ok](#title)"
                    ]

                let result = checkFiles docs ((=) "README.md")
                Expect.isEmpty result.Failures "shorter nested fences do not end an example"
                Expect.equal result.LinksChecked 1 "only prose links are checked")
            testCase "valid local links, code-span headings, and duplicate anchors pass" (fun () ->
                let docs =
                    [
                        "README.md",
                        "# Top\n\nSee [Guide](docs/guide.md#usage-and-api), [Second](docs/guide.md#notes-1), [Code](src/App.fs), and [Web](https://example.test).\n"
                        "docs/guide.md",
                        "# Guide\n\n## `Usage` and API\n\n## Notes\n\n## Notes\n\nBack to [root](../README.md#top) and [here](#notes).\n"
                    ]

                let existing = set [ "README.md"; "docs/guide.md"; "src/App.fs" ]
                let result = checkFiles docs existing.Contains
                Expect.isEmpty result.Failures "valid local links and anchors should pass"
                Expect.equal result.FilesChecked 2 "counts checked files"
                Expect.equal result.LinksChecked 5 "counts local links and skips external URLs")
            testCase "broken files, missing anchors, and parent escapes fail with line numbers" (fun () ->
                let docs =
                    [
                        "docs/guide.md",
                        "# Guide\n\n[Missing](missing.md)\n[BadAnchor](#nope)\n[Escape](../../outside.md)\n"
                    ]

                let existing = set [ "docs/guide.md" ]
                let result = checkFiles docs existing.Contains

                Expect.equal
                    result.Failures
                    [|
                        "docs/guide.md:3: broken link target 'missing.md'."
                        "docs/guide.md:4: missing anchor '#nope' in 'docs/guide.md'."
                        "docs/guide.md:5: broken link target '../../outside.md'."
                    |]
                    "reports each broken target with file and line")
            testCase "links inside fenced code blocks are ignored" (fun () ->
                let docs =
                    [
                        "README.md", "# Title\n\n```markdown\n[Ignored](does-not-exist.md#missing)\n```\n"
                    ]

                let existing = set [ "README.md" ]
                let result = checkFiles docs existing.Contains
                Expect.isEmpty result.Failures "fenced code examples should not fail"
                Expect.equal result.LinksChecked 0 "fenced code links are not counted")
        ]
