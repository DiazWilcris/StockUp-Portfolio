using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using StockUp.App.Inventory;

// A rehearsal format for the three quiesced SQLite stores in the local lab.
internal static class LabSyncBackup
{
    private static readonly string[] Stores = ["servidor.db", "windows.db", "redmi.db"];
    private static ReadOnlySpan<byte> Header => "STOCKUP-LAB-BACKUP-1"u8;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int MaxSnapshotSize = 32 * 1024 * 1024;

    internal static void Capture(string source, string archivePath, byte[] key)
    {
        var snapshots = Directory.CreateTempSubdirectory("StockUp-Snapshots-");
        var staging = archivePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        using var buffer = new MemoryStream();
        try
        {
            using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
            {
                long total = 0;
                foreach (var name in Stores)
                {
                    var databasePath = Path.Combine(source, name);
                    if (!File.Exists(databasePath))
                        throw new FileNotFoundException($"Falta una base de la sesión de prueba: {name}.", databasePath);
                    var snapshot = Path.Combine(snapshots.FullName, name);
                    using (var database = new PlatformDatabase(databasePath))
                        database.Execute("VACUUM INTO ?", snapshot);
                    total += new FileInfo(snapshot).Length;
                    if (total > MaxSnapshotSize)
                        throw new InvalidDataException("La copia supera el tamaño admitido por el ensayo.");
                    VerifyDatabase(snapshot);
                    archive.CreateEntryFromFile(snapshot, name);
                }
            }
            VerifySet(snapshots.FullName);
            var plain = buffer.GetBuffer().AsSpan(0, (int)buffer.Length);
            var nonce = RandomNumberGenerator.GetBytes(NonceSize);
            var encrypted = new byte[plain.Length];
            var tag = new byte[TagSize];
            using (var cipher = new AesGcm(key, TagSize))
                cipher.Encrypt(nonce, plain, encrypted, tag, Header);
            using (var file = new FileStream(staging, FileMode.CreateNew, FileAccess.Write))
            {
                file.Write(Header);
                file.Write(nonce);
                file.Write(tag);
                file.Write(encrypted);
                file.Flush(flushToDisk: true);
            }
            File.Move(staging, archivePath);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer.GetBuffer());
            File.Delete(staging);
            snapshots.Delete(recursive: true);
        }
    }

    internal static void Restore(string archivePath, string destination, byte[] key)
    {
        if (Directory.Exists(destination) || File.Exists(destination))
            throw new IOException("La restauración requiere una carpeta nueva.");

        using var file = File.OpenRead(archivePath);
        var prefixLength = Header.Length + NonceSize + TagSize;
        if (file.Length <= prefixLength || file.Length > MaxSnapshotSize + 4096)
            throw new InvalidDataException("El tamaño de la copia de prueba no es válido.");
        var prefix = new byte[prefixLength];
        file.ReadExactly(prefix);
        if (!prefix.AsSpan(0, Header.Length).SequenceEqual(Header))
            throw new InvalidDataException("Formato de copia de prueba desconocido.");
        var encrypted = new byte[file.Length - prefixLength];
        file.ReadExactly(encrypted);
        var plain = new byte[encrypted.Length];
        var staging = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var cipher = new AesGcm(key, TagSize))
                cipher.Decrypt(prefix.AsSpan(Header.Length, NonceSize), encrypted,
                    prefix.AsSpan(Header.Length + NonceSize, TagSize), plain, Header);
            using var archive = new ZipArchive(new MemoryStream(plain, writable: false), ZipArchiveMode.Read);
            if (archive.Entries.Count != Stores.Length ||
                !archive.Entries.Select(entry => entry.FullName).Order().SequenceEqual(Stores.Order()) ||
                archive.Entries.Sum(entry => entry.Length) > MaxSnapshotSize)
                throw new InvalidDataException("La copia de prueba no contiene el conjunto esperado.");
            Directory.CreateDirectory(staging);
            foreach (var name in Stores)
            {
                var snapshot = Path.Combine(staging, name);
                archive.GetEntry(name)!.ExtractToFile(snapshot);
                VerifyDatabase(snapshot);
            }
            VerifySet(staging);
            Directory.Move(staging, destination);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
            if (Directory.Exists(staging))
                Directory.Delete(staging, recursive: true);
        }
    }

    // Evidence from a device can be newer than the recovered server. Report it without replaying it.
    internal static Guid[] UnmatchedReceipts(string serverPath, params string[] devicePaths)
    {
        if (!File.Exists(serverPath) || devicePaths.Any(path => !File.Exists(path)))
            throw new FileNotFoundException("Falta una base para conciliar los recibos.");
        using var server = new PlatformDatabase(serverPath);
        return devicePaths.SelectMany(ReadAcknowledgements)
            .Where(ack =>
            {
                var row = server.Query("SELECT decision, sequence, balance_after FROM sync_receipt WHERE id = ?", ack.Id.ToString("D"))
                    .SingleOrDefault();
                return row is null || row[0] != ack.Result.Decision.ToString() ||
                    row[1] != ack.Result.Sequence.ToString(CultureInfo.InvariantCulture) ||
                    row[2] != (ack.Result.BalanceAfter?.ToString(CultureInfo.InvariantCulture) ?? "");
            })
            .Select(ack => ack.Id).Distinct().ToArray();
    }

    private static SyncAcknowledgement[] ReadAcknowledgements(string path)
    {
        using var device = new PlatformDatabase(path);
        if (device.Query("SELECT name FROM sqlite_schema WHERE type = 'table' AND name = 'http_sync_receipt'").Count == 0)
            return [];
        return device.Query("SELECT receipt FROM http_sync_receipt")
            .Select(row => JsonSerializer.Deserialize<SyncAcknowledgement>(row[0])
                ?? throw new InvalidDataException("Falta el contenido de un recibo del dispositivo."))
            .ToArray();
    }

    private static void VerifySet(string directory)
    {
        var missing = UnmatchedReceipts(Path.Combine(directory, Stores[0]),
            Path.Combine(directory, Stores[1]), Path.Combine(directory, Stores[2]));
        if (missing.Length > 0)
            throw new InvalidDataException($"La copia requiere conciliar {missing.Length} recibos con el servidor.");
    }

    private static void VerifyDatabase(string path)
    {
        using var database = new PlatformDatabase(path);
        var integrity = database.Query("PRAGMA integrity_check");
        if (integrity.Count != 1 || integrity[0][0] != "ok" || database.Query("PRAGMA foreign_key_check").Count != 0)
            throw new InvalidDataException("Una base de la copia de prueba no supera la comprobación de SQLite.");
    }
}
