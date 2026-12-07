module Galatea.App.TerminalInputTests

open System
open System.Text
open Expecto
open Galatea.Terminal
open Galatea.Tui

let private mapChord chord =
    match KeyChord.tryParse chord with
    | Some press ->
        let mapped = TerminalInput.mapPress press
        if mapped = press then chord else KeyChord.format mapped
    | None -> chord

let private decode (chunks: byte array list) =
    let decoder = InputDecoder()

    [
        for chunk in chunks do
            yield! decoder.Feed(ReadOnlySpan chunk)
        yield! decoder.Flush()
    ]

let tests =
    testList
        "terminal input/unit"
        [
            testCase "ordinary Ctrl+_ is the undo chord and legacy aliases name the keys terminals send"
            <| fun () ->
                Expect.equal
                    (decode [ [| 0x1fuy |] ])
                    [
                        KeyInput
                            {
                                Key = Key.Character "_"
                                Modifiers = Modifiers.Ctrl
                            }
                    ]
                    "Ctrl+_ decodes directly"

                Expect.equal
                    (KeyChord.tryParse "Ctrl+_")
                    (Some
                        {
                            Key = Key.Character "_"
                            Modifiers = Modifiers.Ctrl
                        })
                    "preference chord"

                Expect.equal (mapChord "Ctrl+A") "Ctrl+A" "other shortcuts unchanged"
                Expect.equal (mapChord "Ctrl+I") "Tab" "legacy Ctrl+I is Tab"
                Expect.equal (mapChord "Ctrl+M") "Enter" "legacy Ctrl+M is Enter"
                Expect.equal (mapChord "Ctrl+i") "Tab" "lowercase Ctrl+i is Tab"
                Expect.equal (mapChord "Ctrl+m") "Enter" "lowercase Ctrl+m is Enter"
                Expect.equal (mapChord "Ctrl+J") "Enter" "legacy Ctrl+J is Enter"
                Expect.equal (mapChord "Ctrl+j") "Enter" "lowercase Ctrl+j is Enter"
                Expect.equal (mapChord "Ctrl+H") "Backspace" "legacy Ctrl+H is Backspace"
                Expect.equal (mapChord "Ctrl+h") "Backspace" "lowercase Ctrl+h is Backspace"
            testCase "split paste markers keep a pasted Ctrl+_ as text and the later key as a key"
            <| fun () ->
                let events =
                    decode
                        [
                            Encoding.ASCII.GetBytes "before\u001b[20"
                            [| 0x30uy; 0x7euy; 0x1fuy |]
                            Encoding.ASCII.GetBytes "paste\u001b[201"
                            [| 0x7euy; 0x1fuy |]
                        ]

                Expect.equal
                    events
                    [
                        TextInput "before"
                        Paste "\u001fpaste"
                        KeyInput
                            {
                                Key = Key.Character "_"
                                Modifiers = Modifiers.Ctrl
                            }
                    ]
                    "paste bytes and marker boundaries survive"
        ]
