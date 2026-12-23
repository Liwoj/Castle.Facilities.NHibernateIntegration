function Initialize-TestDatabase($Server, $Root) {
    $connection = [System.Data.SqlClient.SqlConnection]::new(
        "Server=$Server;Database=master;Integrated Security=SSPI;Pooling=false")
    try {
        $connection.Open()
        $path = $Root.Replace("'", "''")
        foreach ($db in 'test','test2') {
            $command = $connection.CreateCommand()
            $command.CommandText = "CREATE DATABASE [$db] ON PRIMARY (NAME=[$db], FILENAME=N'$path\$db.mdf')
                LOG ON (NAME=[$($db)_log], FILENAME=N'$path\$db.ldf')"
            $command.ExecuteNonQuery() | Out-Null
        }
    }
    finally { $connection.Dispose() }

    # The test assembly embeds XML files, so redirect connections before compilation.
    $files = Get-ChildItem "$Root/src/Castle.Facilities.NHibernateIntegration.Tests" -Recurse -File -Include *.xml,*.config
    foreach ($file in $files) {
        $text = [IO.File]::ReadAllText($file.FullName)
        $updated = $text.Replace('Server=.\SQLEXPRESS;', "Server=$Server;").Replace('Data Source=.;', "Data Source=$Server;")
        if ($updated -cne $text) { [IO.File]::WriteAllText($file.FullName, $updated) }
    }
}
