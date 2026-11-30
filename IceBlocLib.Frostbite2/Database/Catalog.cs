using IceBlocLib.Frostbite2;
using IceBlocLib.Utility;
using System.IO.Compression;
using System.Text;

namespace IceBlocLib.Frostbite.Database;

public class Catalog : IDisposable
{
    public Dictionary<string, CatalogEntry> Entries = new();
    public Dictionary<int, BinaryReader> CasStreams = new();
    private readonly Dictionary<string, int> StreamIndices = new(StringComparer.OrdinalIgnoreCase);
    private int nextStreamIndex;

    public Catalog(string path) : this(new[] { path })
    {
    }

    public Catalog(IEnumerable<string> catalogPaths)
    {
        foreach (string path in catalogPaths)
        {
            IO.DecryptAndCache(path);

            // Catalogs in Update may share the same filename as Data\\cas.cat;
            // the cache path therefore includes the source path identity.
            using var r = new BinaryReader(File.OpenRead(IO.GetCacheFilePath(path)));
            switch (Settings.CurrentGame)
                {
                case Game.Battlefield3:
                case Game.Warfighter:
                    {
                        r.BaseStream.Position += 16;
                        Dictionary<int, int> catalogStreamIndices = OpenCatalogStreams(path);
                        while (r.BaseStream.Position < r.BaseStream.Length)
                        {
                            CatalogEntry catEntry = r.ReadCatalogEntry();
                            if (catalogStreamIndices.TryGetValue(catEntry.CasFileIndex, out int streamIndex))
                                catEntry.CasFileIndex = streamIndex;

                            // Later catalogs (such as the Patch catalog) take
                            // precedence when the same SHA appears more than once.
                            Entries[Convert.ToBase64String(catEntry.SHA)] = catEntry;
                        }
                    }
                    break;
                default:
                    break;
            }
        }
    }

    private Dictionary<int, int> OpenCatalogStreams(string catalogPath)
    {
        string catalogDirectory = Path.GetDirectoryName(Path.GetFullPath(catalogPath))!;
        Dictionary<int, int> catalogStreamIndices = new();

        foreach (string file in Directory.EnumerateFiles(catalogDirectory, "cas_*.cas", SearchOption.TopDirectoryOnly))
        {
            string fileName = Path.GetFileNameWithoutExtension(file);
            if (!fileName.StartsWith("cas_", StringComparison.OrdinalIgnoreCase) ||
                !int.TryParse(fileName.AsSpan(4), out int catalogIndex))
                continue;

            int streamIndex = OpenStream(file);
            catalogStreamIndices[catalogIndex] = streamIndex;
        }

        return catalogStreamIndices;
    }

    private int OpenStream(string path)
    {
        string fullPath = Path.GetFullPath(path);
        if (StreamIndices.TryGetValue(fullPath, out int existingIndex))
            return existingIndex;

        int index = nextStreamIndex++;
        CasStreams.Add(index, new(File.OpenRead(fullPath), Encoding.ASCII, true));
        StreamIndices.Add(fullPath, index);
        return index;
    }

    public CatalogEntry AddNonCasEntry(byte[] sha, string bundlePath, uint offset, int dataSize, bool isCompressed = false)
    {
        CatalogEntry entry = new()
        {
            SHA = sha,
            Offset = offset,
            DataSize = dataSize,
            CasFileIndex = OpenStream(bundlePath),
            IsCompressed = isCompressed
        };
        Entries[Convert.ToBase64String(sha)] = entry;
        return entry;
    }

    public CatalogEntry GetEntry(byte[] sha)
    {
        if (!Entries.TryGetValue(Convert.ToBase64String(sha), out var entry))
            throw new Exception($"SHA {Convert.ToBase64String(sha)} was not found in the Cas entry list.");
        return entry;
    }

    public byte[] Extract(byte[] sha, bool isBundle, InternalAssetType type)
    {
        // Throw an exception if we can't find a chunk with the given SHA.
        var entry = GetEntry(sha);

        bool compressed = false;

        switch (Settings.CurrentGame)
        {
            case Game.Battlefield3:
                {
                    if (type == InternalAssetType.RES)
                        compressed = true;
                    else if (type == InternalAssetType.EBX)
                        compressed = false;
                    else if (type == InternalAssetType.Chunk)
                        compressed = entry.IsCompressed;

                    BinaryReader r = CasStreams[entry.CasFileIndex];
                    r.BaseStream.Position = entry.Offset;

                    if (compressed)
                        return ZLibDecompress(r, entry.DataSize);
                    else
                        return r.ReadBytes(entry.DataSize);
                }
            case Game.Warfighter:
                {
                    if (type == InternalAssetType.RES)
                        compressed = true;
                    else if (type == InternalAssetType.EBX)
                        compressed = true;
                    else if (type == InternalAssetType.Chunk)
                        compressed = entry.IsCompressed;

                    BinaryReader r = CasStreams[entry.CasFileIndex];
                    r.BaseStream.Position = entry.Offset;

                    if (compressed)
                        return ZLibDecompress(r, entry.DataSize);
                    else
                        return r.ReadBytes(entry.DataSize);
                }
        }
        return null;
    }


    private byte[] ZLibDecompress(BinaryReader r, int size)
    {
        using var s = new MemoryStream();

        long startOffset = r.BaseStream.Position;

        while (r.BaseStream.Position < startOffset + size - 8)
        {
            int uSize = r.ReadInt32(true);
            int cSize = r.ReadInt32(true);

            using var memory = new MemoryStream(r.ReadBytes(cSize));
            using var deflator = new ZLibStream(memory, CompressionMode.Decompress);

            try
            {
                deflator.CopyTo(s);
            }
            catch
            {
                memory.CopyTo(s);
            }
        }

        return s.ToArray();
    }

    public byte[] CasChunkPayload(CatalogEntry entry)
    {
        return null;
    }

    protected virtual void Dispose(bool disposing)
    {
        if (disposing)
        {
            foreach (var stream in CasStreams)
            {
                stream.Value.Close();
            }

            CasStreams.Clear();
        }
    }

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }
}
