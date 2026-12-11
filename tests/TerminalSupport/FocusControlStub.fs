module internal FocusControlStub

open Galatea.Terminal

let create next previous vertical horizontal focus =
    { new IFocusControl with
        member _.FocusNext() = next ()
        member _.FocusPrevious() = previous ()
        member _.FocusVertical delta = vertical delta
        member _.FocusHorizontal delta = horizontal delta
        member _.Focus key = focus key
    }

let noop = create ignore ignore ignore ignore ignore
