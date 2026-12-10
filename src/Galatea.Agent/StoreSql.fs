namespace Galatea.Agent

open System
open System.IO
open Microsoft.Data.Sqlite

module internal StoreSql =
    let newId () = Guid.NewGuid().ToString("N")

    let toUnix (time: DateTimeOffset) = time.ToUnixTimeMilliseconds()

    let ofUnix (value: int64) =
        try
            DateTimeOffset.FromUnixTimeMilliseconds value
        with :? ArgumentOutOfRangeException as error ->
            raise (InvalidDataException("Invalid stored timestamp.", error))

    let parameter (command: SqliteCommand) (name: string) (value: objnull) =
        command.Parameters.AddWithValue(name, value) |> ignore

    let optional (value: 'T option) : objnull =
        match value with
        | Some v -> box v
        | None -> box DBNull.Value

    let inline private withCommand (transaction: SqliteTransaction) sql (parameters: (string * objnull) list) action =
        use command = new SqliteCommand(sql, transaction.Connection, transaction)

        for name, value in parameters do
            parameter command name value

        action command

    let execute transaction sql parameters =
        withCommand transaction sql parameters _.ExecuteNonQuery()

    let hasRow transaction sql parameters =
        withCommand transaction sql parameters (fun command ->
            use reader = command.ExecuteReader()
            reader.Read())

    let query transaction sql parameters (read: SqliteDataReader -> 'T) =
        withCommand transaction sql parameters (fun command ->
            use reader = command.ExecuteReader()

            [
                while reader.Read() do
                    yield read reader
            ])

    let text (reader: SqliteDataReader) (index: int) =
        if reader.IsDBNull index then
            None
        else
            Some(reader.GetString index)

    let integer (reader: SqliteDataReader) (index: int) =
        if reader.IsDBNull index then
            None
        else
            Some(reader.GetInt64 index)
