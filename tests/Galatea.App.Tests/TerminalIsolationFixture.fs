namespace Galatea.Tui

type internal GateFixture =
    static member Value = 7

namespace Galatea.Terminal

open System.Runtime.InteropServices

module internal Fixture =
    let fromSignature (value: Galatea.Protocol.RecordId option) = value.IsSome

    let fromBody () = Galatea.Tui.GateFixture.Value

    [<DllImport("System.Native", EntryPoint = "test_private_import")>]
    extern int privateImport()
