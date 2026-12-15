module internal LoopbackHttp

open System.Net
open System.Net.Sockets

let listenHttp () =
    let addressInUse =
        SocketException(int SocketError.AddressAlreadyInUse).NativeErrorCode

    let rec bind remaining =
        use probe = new TcpListener(IPAddress.Loopback, 0)
        probe.Start()
        let port = (probe.LocalEndpoint :?> IPEndPoint).Port
        let endpoint = $"http://127.0.0.1:%d{port}/"
        probe.Stop()
        let listener = new HttpListener()

        try
            listener.Prefixes.Add endpoint
            listener.Start()
            listener, endpoint
        with
        | :? HttpListenerException as error when
            remaining > 0
            // HttpListener reports a duplicate prefix as 400 on Unix or ERROR_ALREADY_EXISTS on Windows.
            && (error.ErrorCode = 400 || error.ErrorCode = 183 || error.ErrorCode = addressInUse)
            ->
            listener.Close()
            bind (remaining - 1)
        | _ ->
            listener.Close()
            reraise ()

    bind 15
