using System;
using Microsoft.Data.SqlClient;

namespace DbSync
{
    internal static class Program
    {
        private static int Main(string[] args)
        {
            if (args.Length != 0 && args.Length != 2)
            {
                Console.Error.WriteLine("Usage: DbSync [source-connection-string destination-connection-string]");
                return 2;
            }

            string source = args.Length == 2 ? args[0] : Environment.GetEnvironmentVariable("DBSYNC_SOURCE");
            string destination = args.Length == 2 ? args[1] : Environment.GetEnvironmentVariable("DBSYNC_DESTINATION");
            if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(destination))
            {
                Console.Error.WriteLine("Supply both connection strings or set DBSYNC_SOURCE and DBSYNC_DESTINATION.");
                return 2;
            }

            try
            {
                using (var sourceConnection = new SqlConnection(source))
                using (var destinationConnection = new SqlConnection(destination))
                {
                    sourceConnection.Open();
                    destinationConnection.Open();
                    int changes = SchemaSynchronizer.Sync(sourceConnection, destinationConnection);
                    Console.WriteLine("Schema sync completed. DDL statements applied: " + changes);
                }
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine("Schema sync failed: " + error.Message);
                return 1;
            }
        }
    }
}
