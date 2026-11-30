using IceBloc.Utility;
using IceBlocLib.Frostbite;
using IceBlocLib.Frostbite.Database;
using IceBlocLib.Frostbite2;
using IceBlocLib.Utility;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace IceBlocLib.Frostbite2;

public class IO : IOInterface
{
    public static Dictionary<string, bool> DataBaseObjects = new(StringComparer.OrdinalIgnoreCase);
    public static DbObject ActiveDataBaseObject;
    public static Catalog ActiveCatalog = null;
    public static DbMetaData MetaData;
    public static Dictionary<(string, InternalAssetType), AssetListItem> Assets = new();
    public static Game ActiveGame;
    public static Dictionary<Guid, (CatalogEntry Entry, bool IsBundle, bool IsCas)> ChunkTranslations = new();

    /// <summary>
    /// Finds the given chunk and gets its contents.
    /// </summary>
    public static byte[] GetChunk(Guid streamingChunkId)
    {
        var t = ChunkTranslations[streamingChunkId];
        return ActiveCatalog.Extract(t.Entry.SHA, t.IsBundle, InternalAssetType.Chunk);
    }

    /// <summary>
    /// Opens a Frostbite database file, tries to decrypt it and saves it to the cache.
    /// </summary>
    public static bool DecryptAndCache(string path)
    {
        string cachePath = GetCacheFilePath(path);
        if (!File.Exists(cachePath))
        {
            using (var r = new BinaryReader(File.OpenRead(path)))
            {
                byte[] magic = r.ReadBytes(4);
                byte[] data;

                // Is XOR encrypted.
                if (magic.SequenceEqual(new byte[] { 0x00, 0xD1, 0xCE, 0x00 }) ||
                    magic.SequenceEqual(new byte[] { 0x00, 0xD1, 0xCE, 0x01 }))
                {
                    r.BaseStream.Position = 296; // Skip the signature.
                    var key = r.ReadBytes(260);
                    for (int i = 0; i < key.Length; i++)
                    {
                        key[i] ^= 0x7B; // XOR with 0x7B (Bytes 257, 258 and 259 are unused).
                    }
                    byte[] encryptedData = r.ReadUntilStreamEnd();
                    data = new byte[encryptedData.Length];
                    for (int i = 0; i < encryptedData.Length; i++)
                        data[i] = (byte)(key[i % 257] ^ encryptedData[i]);
                }
                // Is not XOR encrypted but has sequence + key.
                else if (magic.SequenceEqual(new byte[] { 0x00, 0xD1, 0xCE, 0x03 }))
                {
                    r.BaseStream.Position = 296; // Skip the signature.
                    r.ReadBytes(260); // Empty key.
                    data = r.ReadUntilStreamEnd();
                }
                // Not encrypted.
                else
                {
                    r.BaseStream.Position = 0; // Go back to the start of the file;
                    data = r.ReadUntilStreamEnd(); // Read data.
                }

                // Write the Catalog to file to cache it.
                Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
                File.WriteAllBytes(cachePath, data);
            }
            return false;
        }
        return true;
    }

    public static string GetCacheFilePath(string path)
    {
        string fullPath = Path.GetFullPath(path);
        string pathHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fullPath)));
        return Path.Combine("Cache", Settings.CurrentGame.ToString(), $"{pathHash}_{Path.GetFileName(path)}");
    }

    public static void LoadSbFile(string path, bool isToc)
    {
        try
        {
            bool wasCached = DecryptAndCache(path);
            using (var reader = new BinaryReader(File.OpenRead(GetCacheFilePath(path))))
                ActiveDataBaseObject = new DbObject(reader);
            var adboData = ActiveDataBaseObject.Data as List<DbObject>;
            if (adboData is not null)
            {
                bool isCas = false;
                string databaseKey = GetDatabaseKey(path);
                // Check for cas.
                if (isToc)
                {
                    foreach (var element in adboData)
                    {
                        if (element.Name == "cas")
                            isCas = (bool)element.Data;
                    }

                    DataBaseObjects[databaseKey] = isCas;
                }
                else if (!DataBaseObjects.TryGetValue(databaseKey, out isCas))
                {
                    Console.WriteLine($"No matching TOC found for \"{path}\", skipping...");
                    return;
                }

                string bundlePath = isToc ? Path.ChangeExtension(path, ".sb") : path;

                foreach (var element in adboData)
                {
                    if (element.Name == "bundles")
                    {
                        foreach (DbObject asset in element.Data as List<DbObject>)
                        {
                            LoadDbObject(asset, false, isCas, bundlePath);
                        }
                    }
                    // If we have pure chunks.
                    else if (element.Name == "chunks")
                    {
                        LoadDbObject(element, true, isCas, bundlePath);
                    }
                }
            }

            if (wasCached)
                Console.WriteLine($"Loaded file \"{path}\" from Cache.");
            else
                Console.WriteLine($"Loaded file \"{path}\".");

        }
        catch
        {
            Console.WriteLine($"Tried to load an unsupported file \"{path}\", skipping...");
        }
    }

    public static void LoadNonCasFile(string path)
    {
        LoadSbFile(path, false);
    }

    private static string GetDatabaseKey(string path) => Path.GetFullPath(Path.ChangeExtension(path, null));

    public static void LoadDbObject(DbObject asset, bool isChunks, bool isCas, string bundlePath)
    {
        if (!isChunks)
        {
            if (Settings.LoadMode == AssetLoadMode.All || Settings.LoadMode == AssetLoadMode.OnlyRes)
            {
                // If we have RES information, use it.
                if (!(asset.GetField("res") is null || (asset.GetField("res").Data as List<DbObject>).Count == 0))
                {
                    HandleResData(asset, isCas, bundlePath);
                }
            }
            if (Settings.LoadMode == AssetLoadMode.All || Settings.LoadMode == AssetLoadMode.OnlyEbx)
            {
                // If we have EBX information, use it.
                if (!(asset.GetField("ebx") is null || (asset.GetField("ebx").Data as List<DbObject>).Count == 0))
                {
                    HandleEbxData(asset, isCas, bundlePath);
                }
            }
            // If we have ChunkBundle information, use it.
            if (!(asset.GetField("chunks") is null || (asset.GetField("chunks").Data as List<DbObject>).Count == 0))
            {
                HandleChunkData(asset.GetField("chunks"), isChunks, isCas, bundlePath);
            }
        }

        else
        {
            HandleChunkData(asset, isChunks, isCas, bundlePath);
        }
    }

    public static void HandleEbxData(DbObject asset, bool isCas, string bundlePath)
    {
        List<DbObject> ebxData = asset.GetField("ebx").Data as List<DbObject>;

        for (int i = 0; i < ebxData.Count; i++)
        {
            string idString = ebxData[i].GetField("name").Data as string ?? string.Empty;

            ResType type = ResType.EBX;
            long size = Convert.ToInt64(ebxData[i].GetField("size").Data);
            byte[]? sha = ebxData[i].GetField("sha1")?.Data as byte[];
            DbObject? offset = ebxData[i].GetField("offset");
            if (!isCas && offset is not null && sha is null)
                sha = SHA1.HashData(Encoding.UTF8.GetBytes(idString));
            if (sha is null)
                continue;

            if (!isCas && offset is not null)
                ActiveCatalog.AddNonCasEntry(sha, bundlePath, Convert.ToUInt32(offset.Data), checked((int)size));

            var item = new AssetListItem(idString, type.ToString(), InternalAssetType.EBX, size, sha);

            // Later Update bundles override base-game versions with the same asset name.
            Assets[(idString, InternalAssetType.EBX)] = item;
        }
    }

    public static void HandleResData(DbObject asset, bool isCas, string bundlePath)
    {
        List<DbObject> resData = asset.GetField("res").Data as List<DbObject>;

        for (int i = 0; i < resData.Count; i++)
        {
            string idString = resData[i].GetField("name").Data as string ?? string.Empty;

            ResType type = (ResType)(int)resData[i].GetField("resType").Data;
            long size = Convert.ToInt64(resData[i].GetField("size").Data);
            byte[]? sha = resData[i].GetField("sha1")?.Data as byte[];
            DbObject? offset = resData[i].GetField("offset");
            if (!isCas && offset is not null && sha is null)
                sha = SHA1.HashData(Encoding.UTF8.GetBytes(idString));
            if (sha is null)
                continue;

            if (!isCas && offset is not null)
                ActiveCatalog.AddNonCasEntry(sha, bundlePath, Convert.ToUInt32(offset.Data), checked((int)size));

            var item = new AssetListItem(idString, type.ToString(), InternalAssetType.RES, size, sha);

            // Later Update bundles override base-game versions with the same asset name.
            Assets[(idString, InternalAssetType.RES)] = item;
        }
    }

    public static void HandleChunkData(DbObject asset, bool isChunk, bool isCas, string bundlePath)
    {
        var chunks = asset.Data as List<DbObject>;
        for (int i = 0; i < chunks.Count; i++)
        {
            try
            {
                Guid chunkGuid = (Guid)chunks[i].GetField("id").Data;

                if (isCas)
                {
                    var chunkSha = chunks[i].GetField("sha1")?.Data as byte[];
                    if (chunkSha is not null)
                    {
                        // Process bundles in order so Update metadata overrides the base-game mapping.
                        CatalogEntry e = new();
                        e.SHA = chunkSha;
                        ChunkTranslations[chunkGuid] = (e, isChunk, isCas);
                        if ((chunkGuid.ToByteArray()[15] & 1) == 1)
                        {
                            ActiveCatalog.Entries[Convert.ToBase64String(chunkSha)].IsCompressed = true;
                        }
                    }
                }
                else
                {
                    var chunkOffset = chunks[i].GetField("offset");
                    var chunkSize = chunks[i].GetField("size");
                    if (chunkOffset is not null && chunkSize is not null)
                    {
                        byte[] sha = SHA1.HashData(chunkGuid.ToByteArray());
                        CatalogEntry e = ActiveCatalog.AddNonCasEntry(
                            sha, bundlePath, Convert.ToUInt32(chunkOffset.Data), Convert.ToInt32(chunkSize.Data),
                            (chunkGuid.ToByteArray()[15] & 1) == 1);
                        ChunkTranslations[chunkGuid] = (e, isChunk, isCas);
                    }
                }
            }
            catch (Exception e)
            {
                Console.WriteLine("ChunkError: " + e.Message);
            }
        }
    }

    /// <summary>
    /// Makes sure the given path exists.
    /// </summary>
    public static string EnsurePath(string path, string extension)
    {
        if (!Path.Exists($"Output\\{Settings.CurrentGame}"))
            Directory.CreateDirectory($"Output\\{Settings.CurrentGame}");

        return $"Output\\{Settings.CurrentGame}\\" + Path.GetFileNameWithoutExtension(path) + extension;
    }

    public static void Dump(object o, string path)
    {
        FieldInfo[] info = o.GetType().GetFields();
        using var w = new StreamWriter(EnsurePath(path, "_dump.txt"));

        w.WriteLine(o.GetType().Name + ":");
        foreach (FieldInfo fi in info)
        {
            object value = fi.GetValue(o);
            w.Write($"\t{fi.FieldType.Name} {fi.Name}");
            if (value is Enum)
            {
                w.WriteLine($" = {(value as Enum).ToString("g")} ({(value as Enum).ToString("d")})");
            }
            else
            {
                if (value is Array)
                {
                    w.Write($"[{(value as Array).Length}] = ");
                    foreach (object val in value as Array)
                    {
                        w.Write($"{val.ToString()}, ");
                    }
                    w.WriteLine("");
                }
                else
                {
                    w.WriteLine(" = " + value.ToString());
                }
            }
        }
    }

    public static async Task LoadGame()
    {
        // Clear existing DbObject selection.
        DataBaseObjects = new(StringComparer.OrdinalIgnoreCase);
        ChunkTranslations = new();

        ActiveCatalog?.Dispose();
        Assets = new();
        string dataFolder = Path.Combine(Settings.GamePath, "Data");
        string baseCatalog = Path.Combine(dataFolder, "cas.cat");
        if (!File.Exists(baseCatalog))
            throw new FileNotFoundException("Could not find the game's Data\\cas.cat catalog.", baseCatalog);

        // BF3 stores the patch catalog under Update\\Patch\\Data. Load every
        // catalog before reading TOC/SB metadata so updated and DLC SHAs resolve.
        string[] catalogs = Directory.EnumerateFiles(Settings.GamePath, "cas.cat", SearchOption.AllDirectories)
            .OrderBy(path => string.Equals(Path.GetFullPath(path), Path.GetFullPath(baseCatalog), StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        ActiveCatalog = new Catalog(catalogs);

        LoadFolder(dataFolder);
        string updateFolder = Path.Combine(Settings.GamePath, "Update");
        if (Directory.Exists(updateFolder))
            LoadFolder(updateFolder);

    }

    public static void LoadFolder(string path)
    {
        if (!Directory.Exists(path))
            return;

        string[] files = Directory.GetFiles(path, "*", SearchOption.AllDirectories)
            .OrderBy(file => file, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        int i = 0;
        // First load all .toc files.
        foreach (var toc in files)
        {
            if (string.Equals(Path.GetExtension(toc), ".toc", StringComparison.OrdinalIgnoreCase))
            {
                LoadSbFile(toc, true);
                i++;
                Settings.Progress = i / (double)files.Length * 100.0;
            }
        }
        // Then, load all .sb files.
        foreach (var sb in files)
        {
            if (string.Equals(Path.GetExtension(sb), ".sb", StringComparison.OrdinalIgnoreCase))
            {
                if (DataBaseObjects.TryGetValue(GetDatabaseKey(sb), out bool isCas) && isCas)
                    LoadSbFile(sb, false);
                else
                    LoadNonCasFile(sb);
                i++;
                Settings.Progress = i / (double)files.Length * 100.0;
            }
        }
    }

    /// <summary>
    /// Same as <see cref="string.Split(char[]?)"/>, but taking spaces into account when they're inside quotes.
    /// </summary>
    public static string[] SplitLiteral(string input)
    {
        return Regex.Matches(input, @"[\""].+?[\""]|[^ ]+").Cast<Match>().Select(m => m.Value).ToArray();
    }

    public static int GetIndentCount(string input)
    {
        return input.Count(ch => ch == '\t');
    }

    public Dictionary<(string, InternalAssetType), AssetListItem> GetAssets()
    {
        return Assets;
    }
}
