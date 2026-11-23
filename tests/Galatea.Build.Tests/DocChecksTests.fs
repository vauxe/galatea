module Galatea.Build.DocChecksTests

open Expecto
open Galatea.Build.DocChecks

let tests =
    testList
        "unit.doc checks"
        [ testCase "valid local links, code-span headings, and duplicate anchors pass" (fun () ->
              let docs =
                  [ "README.md",
                    "# Top\n\nSee [Guide](docs/guide.md#usage-and-api), [Second](docs/guide.md#notes-1), [Code](src/App.fs), and [Web](https://example.test).\n"
                    "docs/guide.md",
                    "# Guide\n\n## `Usage` and API\n\n## Notes\n\n## Notes\n\nBack to [root](../README.md#top) and [here](#notes).\n" ]

              let existing = set [ "README.md"; "docs/guide.md"; "src/App.fs" ]
              let result = checkFiles docs existing.Contains
              Expect.isEmpty result.Failures "valid local links and anchors should pass"
              Expect.equal result.FilesChecked 2 "counts checked files"
              Expect.equal result.LinksChecked 5 "counts local links and skips external URLs")
          testCase "broken files, missing anchors, and parent escapes fail with line numbers" (fun () ->
              let docs =
                  [ "docs/guide.md",
                    "# Guide\n\n[Missing](missing.md)\n[BadAnchor](#nope)\n[Escape](../../outside.md)\n" ]

              let existing = set [ "docs/guide.md" ]
              let result = checkFiles docs existing.Contains

              Expect.equal
                  result.Failures
                  [| "docs/guide.md:3: broken link target 'missing.md'."
                     "docs/guide.md:4: missing anchor '#nope' in 'docs/guide.md'."
                     "docs/guide.md:5: broken link target '../../outside.md'." |]
                  "reports each broken target with file and line")
          testCase "links inside fenced code blocks are ignored" (fun () ->
              let docs =
                  [ "README.md", "# Title\n\n```markdown\n[Ignored](does-not-exist.md#missing)\n```\n" ]

              let existing = set [ "README.md" ]
              let result = checkFiles docs existing.Contains
              Expect.isEmpty result.Failures "fenced code examples should not fail"
              Expect.equal result.LinksChecked 0 "fenced code links are not counted") ]
