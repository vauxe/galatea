module Galatea.Terminal.TextEditorTests

open Expecto
open Galatea.Terminal

let tests =
    testList
        "text editor"
        [
            testList
                "unit"
                [
                    testCase "deleting and moving act on whole user-perceived characters"
                    <| fun () ->
                        let mutable editor = TextEditor "a👍b🇯🇵é"
                        editor <- editor.DeleteBackward()
                        Expect.equal editor.Text "a👍b🇯🇵" "the combining sequence goes together"
                        editor <- editor.DeleteBackward()
                        Expect.equal editor.Text "a👍b" "the flag goes together"
                        editor <- editor.MoveLeft()
                        editor <- editor.DeleteBackward()
                        Expect.equal editor.Text "ab" "the emoji goes together"
                        Expect.equal editor.Cursor 1 "cursor stays between the remaining characters"
                        editor <- editor.SetCursor 2
                        editor <- editor.Insert "👨‍👩‍👧"
                        editor <- editor.MoveLeft()
                        Expect.equal editor.Cursor 2 "one step crosses the joined family"
                        editor <- editor.SetCursor 3
                        Expect.equal editor.Cursor 2 "an offset inside a cluster moves to its start"

                    testCase "typing is one undo step; other edits are separate steps"
                    <| fun () ->
                        let mutable editor = TextEditor()

                        for character in [ "l"; "a"; "n"; "d"; " "; "中" ] do
                            editor <- editor.Insert character

                        editor <- editor.DeleteBackward()
                        Expect.equal editor.Text "land " "deleted the last character"
                        editor <- editor.Undo()
                        Expect.equal editor.Text "land 中" "undo restores the deletion"
                        editor <- editor.Undo()
                        Expect.equal editor.Text "" "undo removes the whole typed run"
                    testCase "moving the cursor ends a typing run"
                    <| fun () ->
                        let mutable editor = TextEditor()
                        editor <- editor.Insert "ab"
                        editor <- editor.MoveLeft()
                        editor <- editor.Insert "X"
                        Expect.equal editor.Text "aXb" "inserted at the cursor"
                        editor <- editor.Undo()
                        Expect.equal editor.Text "ab" "only the second run is undone"

                    testCase "cursor commands at the current position end typing without changing the text version"
                    <| fun () ->
                        let typed = TextEditor().Insert "a"

                        for ended in [ typed.MoveLineEnd(); typed.MoveRight() ] do
                            Expect.equal ended.Version typed.Version "a cursor operation keeps the text version"
                            Expect.equal ended.Cursor typed.Cursor "the cursor stays in the same position"
                            Expect.equal (ended.Insert("b").Undo()).Text "a" "Undo removes only the second typing run"

                    testCase "a long typing run undoes as one change"
                    <| fun () ->
                        let prefix = String.replicate 8192 "p"
                        let mutable editor = TextEditor prefix

                        for _ in 1..4096 do
                            editor <- editor.Insert "x"

                        editor <- editor.Undo()
                        Expect.equal editor.Text prefix "one undo removes the complete typed run"
                        Expect.isTrue (obj.ReferenceEquals(editor, editor.Undo())) "the run used one history step"
                        let repositioned = (TextEditor "abcd").SetCursor(1).Insert "X"
                        let relocated = repositioned.Replace repositioned.Text
                        let afterRelocation = relocated.Insert "Y"
                        Expect.equal (afterRelocation.Undo()).Text relocated.Text "a moved insertion starts a new step"

                    testCase
                        "preferred display column survives vertical selection but resets on other movement and edits"
                    <| fun () ->
                        let editor = TextEditor "abcdef\nx\nabcdef"
                        let vertical = editor.SetVerticalCursor(8, 5, true)
                        Expect.equal vertical.PreferredColumn (Some 5) "vertical selection retains its target column"
                        Expect.equal vertical.Anchor (Some editor.Cursor) "vertical selection keeps its anchor"
                        Expect.equal editor.PreferredColumn None "the original snapshot remains unchanged"
                        Expect.equal (vertical.MoveLeft()).PreferredColumn None "horizontal movement resets the column"
                        Expect.equal (vertical.SetCursor 1).PreferredColumn None "explicit placement resets the column"
                        Expect.equal (vertical.Insert "z").PreferredColumn None "editing resets the column"

                        Expect.equal
                            (vertical.MoveDocumentEnd(true)).PreferredColumn
                            None
                            "selection commands reset the column"

                    testCase "selection is replaced by typing and removed by deletion"
                    <| fun () ->
                        let mutable editor = TextEditor "hello world"
                        editor <- editor.SetCursor 0
                        editor <- editor.MoveWordRight(true)
                        Expect.equal editor.SelectedText "hello" "word selection"
                        editor <- editor.Insert "bye"
                        Expect.equal editor.Text "bye world" "typing replaces the selection"
                        editor <- editor.MoveDocumentStart().MoveDocumentEnd(true)
                        editor <- editor.DeleteForward()
                        Expect.equal editor.Text "" "deleting a selection"

                    testCase "line and word deletion stop at line and word boundaries"
                    <| fun () ->
                        let mutable editor = TextEditor "first line\nx👍 second word"
                        editor <- editor.MoveDocumentEnd()
                        editor <- editor.DeleteWordBackward()
                        Expect.equal editor.Text "first line\nx👍 second " "previous word"
                        editor <- editor.DeleteToLineStart()
                        Expect.equal editor.Text "first line\n" "before the cursor on this line only"
                        editor <- editor.DeleteToLineStart()
                        Expect.equal editor.Text "first line" "at the line start the preceding newline is removed"
                        editor <- editor.Undo()
                        Expect.equal editor.Text "first line\n" "the newline removal has its own undo step"
                        editor <- editor.SetCursor 5
                        editor <- editor.DeleteToLineEnd()
                        Expect.equal editor.Text "first\n" "after the cursor on this line only"
                        Expect.equal editor.Cursor 5 "the cursor stays"

                    testCase "line deletion at column zero removes CRLF and undo restores both characters"
                    <| fun () ->
                        let original = (TextEditor "first\r\nsecond").SetCursor 7
                        let joined = original.DeleteToLineStart()
                        Expect.equal joined.Text "firstsecond" "the whole newline is removed"
                        Expect.equal joined.Cursor 5 "the cursor is at the join"
                        let restored = joined.Undo()
                        Expect.equal restored.Text original.Text "undo restores the original line break"
                        Expect.equal restored.Cursor original.Cursor "undo restores the start of the second line"

                    testCase "line deletion walks backwards through consecutive newlines"
                    <| fun () ->
                        let original = TextEditor "第一行\n\nlast"
                        let line = original.DeleteToLineStart()
                        let blank = line.DeleteToLineStart()
                        let previous = blank.DeleteToLineStart()
                        let empty = previous.DeleteToLineStart()

                        Expect.equal
                            [ line.Text; blank.Text; previous.Text; empty.Text ]
                            [ "第一行\n\n"; "第一行\n"; "第一行"; "" ]
                            "one logical boundary per action"

                        Expect.equal
                            (empty.DeleteToLineStart()).Version
                            empty.Version
                            "the document start adds no undo entry"

                        Expect.equal (previous.Undo()).Text blank.Text "undo restores one newline"

                    testCase "word-left selection crosses a long word in one movement"
                    <| fun () ->
                        let word = String.replicate 16_384 "x"
                        let original = "lead " + word
                        let editor = TextEditor original
                        let selected = editor.MoveWordLeft(true)
                        Expect.equal selected.Cursor 5 "the cursor reaches the long word's first grapheme"
                        Expect.equal selected.SelectedText word "the whole word is selected"
                        Expect.equal editor.Cursor original.Length "the original editor remains unchanged"
                        let deleted = selected.DeleteWordBackward()
                        Expect.equal deleted.Text "lead " "backspace removes the selection"
                        Expect.equal (deleted.Undo()).Text original "the deletion remains undoable"

                    testCase "word-left and word deletion preserve joined and combining graphemes"
                    <| fun () ->
                        let combined = TextEditor "go é"
                        let selected = combined.MoveWordLeft(true)
                        Expect.equal selected.Cursor 3 "word-left stops before the combining cluster"
                        Expect.equal selected.SelectedText "é" "selection contains the entire cluster"
                        let removed = combined.DeleteWordBackward()
                        Expect.equal removed.Text "go " "word deletion removes the entire cluster"
                        Expect.equal (removed.Undo()).Text combined.Text "undo restores the cluster"

                        let family = TextEditor "go 👨‍👩‍👧"
                        let moved = family.MoveWordLeft(true)
                        Expect.equal moved.Cursor 3 "word-left stops before the joined emoji"
                        Expect.equal moved.SelectedText "👨‍👩‍👧" "selection does not split the emoji"

                        let acrossLines = (TextEditor "first\n\nsecond").MoveWordLeft()
                        Expect.equal acrossLines.Cursor 7 "the second word starts after the empty line"
                        Expect.equal (acrossLines.MoveWordLeft()).Cursor 0 "word-left crosses prior line boundaries"

                    testCase "word operations classify combining and supplementary graphemes consistently"
                    <| fun () ->
                        for word in [ "café"; "résumé"; "𐐀word" ] do
                            let editor = TextEditor word
                            Expect.equal (editor.MoveWordLeft()).Cursor 0 "left crosses the complete word"

                            Expect.equal
                                (editor.MoveWordLeft(true)).SelectedText
                                word
                                "selection includes every grapheme"

                            Expect.equal
                                ((editor.SetCursor 0).MoveWordRight()).Cursor
                                word.Length
                                "right has the same boundary"

                            let removed = editor.DeleteWordBackward()
                            Expect.equal removed.Text "" "backward deletion removes the complete word"
                            Expect.equal (removed.Undo()).Text word "word deletion remains undoable"
                            Expect.equal ((editor.SetCursor 0).DeleteWordForward()).Text "" "forward deletion agrees"

                            Expect.equal
                                (editor.SelectWordAt(word.Length - 1)).SelectedText
                                word
                                "double-click at the last grapheme selects the word"

                        let emoji = TextEditor "abc🙂"

                        Expect.equal
                            (emoji.MoveWordLeft()).Cursor
                            3
                            "emoji are punctuation rather than supplementary letters"

                        let malformed = TextEditor "word\uD800"

                        Expect.equal
                            (malformed.MoveWordLeft()).Cursor
                            4
                            "an unpaired surrogate is a separate non-word cluster"

                        Expect.equal
                            (malformed.DeleteWordBackward()).Text
                            "word"
                            "malformed UTF-16 remains editable without throwing"

                    testCase "grapheme movement uses the current text after edits and history travel"
                    <| fun () ->
                        let original = TextEditor "e👍"
                        let combined = (original.SetCursor 1).Insert "́"
                        Expect.equal combined.Text "é👍" "the inserted mark joins the preceding base"
                        Expect.equal (combined.MoveLeft()).Cursor 0 "left crosses the combined grapheme"
                        Expect.equal (combined.SetCursor 1).Cursor 0 "placement snaps within the new grapheme"

                        let undone = combined.Undo()
                        Expect.equal undone.Text original.Text "undo restores the original text"
                        Expect.equal (undone.MoveLeft()).Cursor 0 "old text has its own boundaries"

                        Expect.equal original.Text "e👍" "the original editor snapshot stays independent"

                    testCase "edits that join following graphemes place the cursor after the complete character"
                    <| fun () ->
                        let original = (TextEditor "👩👧").SetCursor 2
                        let joined = original.Insert "‍"
                        Expect.equal joined.Text "👩‍👧" "insertion joins both neighbouring emoji"
                        Expect.equal joined.Cursor joined.Length "cursor is after the entire joined character"
                        Expect.equal (joined.DeleteBackward()).Text "" "backspace deletes the complete character"

                        Expect.equal
                            (joined.DeleteForward()).Text
                            joined.Text
                            "delete cannot remove part of the character"

                        let undone = joined.Undo()
                        Expect.equal undone.Text original.Text "undo restores the exact insertion range"
                        Expect.equal undone.Cursor original.Cursor "undo restores the original boundary"
                        let flags = (TextEditor "🇨X🇳").SetCursor 2
                        let removed = flags.DeleteForward()
                        Expect.equal removed.Text "🇨🇳" "removing a separator can join two flags"
                        Expect.equal removed.Cursor removed.Length "deletion also respects the new boundary"
                        Expect.equal (removed.DeleteBackward()).Text "" "joined flags delete as one character"

                    testCase "bounded history keeps local changes and restores cursor and selection"
                    <| fun () ->
                        let initial = String.replicate 16_384 "x"
                        let mutable editor = TextEditor initial

                        for _ in 1..260 do
                            editor <- editor.Insert "\n"

                        Expect.equal editor.Length (initial.Length + 260) "all edits were applied"

                        for _ in 1..256 do
                            editor <- editor.Undo()

                        Expect.equal
                            editor.Text
                            (initial + String.replicate 4 "\n")
                            "history keeps the latest 256 edits"

                        Expect.isTrue (obj.ReferenceEquals(editor, editor.Undo())) "older steps were dropped"
                        let selected = (TextEditor "abcdef").SetCursor(2).MoveRight(true)
                        let edited = selected.Insert "Z"
                        let moved = edited.MoveDocumentStart()
                        let undone = moved.Undo()
                        Expect.equal undone.Text selected.Text "undo restores the selected text"
                        Expect.equal undone.Selection selected.Selection "undo restores the original selection"
                    testCase "no-op commands return the same editor and revision"
                    <| fun () ->
                        let finish = TextEditor "a👍"
                        let start = finish.SetCursor 0
                        let boundary = finish.SetCursor 1
                        let vertical = finish.SetVerticalCursor(finish.Cursor, 3)

                        for before, after, command in
                            [
                                start, start.DeleteBackward(), "backspace at the start"
                                start, start.DeleteWordBackward(), "word deletion at the start"
                                start, start.DeleteToLineStart(), "deletion to the start"
                                start, start.MoveLeft(), "left at the start"
                                start, start.MoveWordLeft(), "word left at the start"
                                start, start.MoveLineStart(), "home at the start"
                                start, start.MoveDocumentStart(), "document start at the start"
                                start, start.SetCursor(-1), "clamped cursor placement"
                                boundary, boundary.SetCursor 2, "cursor placement within the same grapheme"
                                finish, finish.DeleteForward(), "delete at the end"
                                finish, finish.DeleteWordForward(), "word deletion at the end"
                                finish, finish.DeleteToLineEnd(), "deletion to the end"
                                finish, finish.MoveRight(), "right at the end"
                                finish, finish.MoveWordRight(), "word right at the end"
                                finish, finish.MoveLineEnd(), "end at the end"
                                finish, finish.MoveDocumentEnd(), "document end at the end"
                                finish, finish.Insert "", "empty insertion"
                                finish, finish.Replace finish.Text, "identical replacement"
                                finish, finish.ClearSelection(), "no selection to clear"
                                finish, finish.Undo(), "empty undo"
                                vertical, vertical.SetVerticalCursor(vertical.Cursor, 3), "same vertical placement"
                            ] do
                            Expect.isTrue (obj.ReferenceEquals(before, after)) command
                            Expect.equal after.Version before.Version command

                    testCase "empty edits preserve consecutive typing history"
                    <| fun () ->
                        let original = TextEditor()
                        let typed = original.Insert "a"
                        let same = typed.Insert ""
                        Expect.isTrue (obj.ReferenceEquals(typed, same)) "no changes after typing"

                        let edited = same.Insert "b"
                        let undone = edited.Undo()
                        Expect.equal undone.Text original.Text "the two characters undo together"
                        Expect.isTrue (obj.ReferenceEquals(undone, undone.Undo())) "there is no empty undo step"
                    testCase "replacing a selection with identical text only collapses the selection"
                    <| fun () ->
                        let selected = (TextEditor "a👍").MoveDocumentStart().MoveDocumentEnd(true)
                        let collapsed = selected.Insert selected.SelectedText
                        Expect.equal collapsed.Text selected.Text "text is unchanged"
                        Expect.equal collapsed.Version selected.Version "the revision is unchanged"
                        Expect.equal collapsed.Cursor selected.Length "the cursor goes to the end"
                        Expect.isFalse collapsed.HasSelection "the selection collapses"
                        Expect.isTrue (obj.ReferenceEquals(collapsed, collapsed.Undo())) "undo is still empty"

                        let deleted = selected.Insert ""
                        Expect.equal deleted.Text "" "empty insertion deletes a nonempty selection"
                        Expect.isGreaterThan deleted.Version selected.Version "deletion advances the revision"

                    testCase "editing returns independent snapshots and advances the version; cursor moves do not"
                    <| fun () ->
                        let mutable editor = TextEditor "text"
                        let original = editor
                        let before = editor.Version
                        editor <- editor.MoveLeft()
                        editor <- editor.MoveDocumentStart().MoveDocumentEnd(true)
                        Expect.equal editor.Version original.Version "movement is not a text change"
                        editor <- editor.Insert "new"
                        let inserted = editor.Version
                        editor <- editor.Undo()
                        Expect.equal original.Text "text" "prior snapshot is unchanged"
                        Expect.isGreaterThan inserted before "an edit advances the version"
                        Expect.isGreaterThan editor.Version inserted "undo advances the version"

                        let replacement = TextEditor "text"
                        let branched = original.Replace "different text"

                        Expect.isGreaterThan
                            replacement.Version
                            editor.Version
                            "a new editor advances the global revision"

                        Expect.isGreaterThan
                            branched.Version
                            replacement.Version
                            "editing an older editor advances it again"


                    testCase "double-click word selection covers words and punctuation runs"
                    <| fun () ->
                        let mutable editor = TextEditor "call foo_bar(1)."
                        editor <- editor.SelectWordAt 6
                        Expect.equal editor.SelectedText "foo_bar" "identifier"
                        editor <- editor.SelectWordAt 12
                        Expect.equal editor.SelectedText "(" "punctuation run"
                        editor <- editor.SelectWordAt 4
                        Expect.isFalse editor.HasSelection "whitespace selects nothing"
                ]
        ]
