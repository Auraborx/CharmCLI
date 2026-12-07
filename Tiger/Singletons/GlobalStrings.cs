using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using Arithmic;
using Tiger.Schema;
using Tiger.Schema.Strings;

namespace Tiger;

public static class Wordlist
{
    private static readonly Dictionary<uint, string> _strings = new Dictionary<uint, string>();
    private const int FileStreamBuffer = 1 << 20;   // 1 MiB file buffer
    private const int ReadBuffer = 1 << 16;         // 64 KiB read buffer

    public static Dictionary<uint, string> Strings => _strings;

    public static void AddFromWordlist()
    {
        if (_strings.Count > 0) // Already filled, dont fill when changing versions as its a waste of time.
            return;

        const string path = "./wordlist.txt.gz";
        if (!File.Exists(path))
        {
            Log.Info($"Wordlist not found, skipping");
            return;
        }

        var stopwatch = Stopwatch.StartNew();

        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                                      bufferSize: FileStreamBuffer, options: FileOptions.SequentialScan);
        using var gz = new GZipStream(fs, CompressionMode.Decompress, leaveOpen: false);

        var pool = ArrayPool<byte>.Shared;
        byte[] readBuf = pool.Rent(ReadBuffer);
        byte[] lineBuf = pool.Rent(ReadBuffer * 4);
        int lineBufLen = 0;

        try
        {
            int bytesRead;
            while ((bytesRead = gz.Read(readBuf, 0, readBuf.Length)) > 0)
            {
                int pos = 0;
                while (pos < bytesRead)
                {
                    int nl = Array.IndexOf(readBuf, (byte)'\n', pos, bytesRead - pos);
                    if (nl == -1)
                    {
                        Helpers.EnsureCapacity(ref lineBuf, lineBufLen + (bytesRead - pos), pool);
                        Buffer.BlockCopy(readBuf, pos, lineBuf, lineBufLen, bytesRead - pos);
                        lineBufLen += bytesRead - pos;
                        break;
                    }
                    else
                    {
                        int chunkLen = nl - pos;
                        Helpers.EnsureCapacity(ref lineBuf, lineBufLen + chunkLen, pool);
                        Buffer.BlockCopy(readBuf, pos, lineBuf, lineBufLen, chunkLen);
                        lineBufLen += chunkLen;

                        int actualLen = lineBufLen;
                        if (actualLen > 0 && lineBuf[actualLen - 1] == (byte)'\r')
                            actualLen--;

                        string s = Encoding.UTF8.GetString(lineBuf, 0, actualLen);
                        uint hash = Helpers.Fnv1a32(s);
                        if (!_strings.ContainsKey(hash))
                        {
                            _strings.Add(hash, s);
                        }

                        lineBufLen = 0;
                        pos = nl + 1;
                    }
                }
            }

            if (lineBufLen > 0)
            {
                int actualLen = lineBufLen;
                if (actualLen > 0 && lineBuf[actualLen - 1] == (byte)'\r')
                    actualLen--;

                string s = Encoding.UTF8.GetString(lineBuf, 0, actualLen);
                uint hash = Helpers.Fnv1a32(s);
                if (!_strings.ContainsKey(hash))
                {
                    _strings.Add(hash, s);
                }
            }
        }
        finally
        {
            pool.Return(readBuf);
            pool.Return(lineBuf);
        }

        stopwatch.Stop();
        Log.Info($"Parsed Wordlist: {stopwatch.ElapsedMilliseconds}ms ({_strings.Count} lines)");
    }

}

[InitializeAfter(typeof(Hash64Map))]
public class GlobalStrings : Strategy.StrategistSingleton<GlobalStrings>
{
    struct StringBiasView
    {
        public string String;
        public TigerHash ContainerHash;
    }

    private readonly ConcurrentDictionary<StringHash, List<StringBiasView>> _strings = new();
    private readonly ConcurrentDictionary<uint, byte> _addedLocalizedStrings = new();     // Voxelight cli29: was a bag (two threads could add one container twice)
    private readonly ConcurrentBag<TigerHash> _localizedStringsBias = new();

    protected override void Initialise()
    {
        Wordlist.AddFromWordlist();

        if (Strategy.IsD1())
        {
            ConcurrentCollections.ConcurrentHashSet<FileHash> vals = PackageResourcer.Get().GetAllHashes<S80800550>();
            Parallel.ForEach(vals, val =>
            {
                Tag<S80800550> tag = FileResourcer.Get().GetSchemaTag<S80800550>(val);
                AddStrings(tag.TagData.CharacterNames);
                AddStrings(tag.TagData.ActivityGlobalStrings);
            });
        }
        // surely this is fine..
        else
        {
            ConcurrentCollections.ConcurrentHashSet<FileHash> vals = PackageResourcer.Get().GetAllHashes<S80802102>(); //TODO: Beyond Light
            Parallel.ForEach(vals, val =>
            {
                Tag<S80802102> tag = FileResourcer.Get().GetSchemaTag<S80802102>(val);
                foreach (S80803C0E entry in tag.TagData.Unk28)
                {
                    if (Strategy.IsPostBL() && entry.Unk10 is not null && entry.Unk10.Hash.GetReferenceHash() == 0x808099EF) // EF998080
                    {
                        AddStrings(FileResourcer.Get().GetFile<LocalizedStrings>(entry.Unk10.Hash));
                    }
                    else if (Strategy.IsBL() && entry.Unk00 is not null)
                    {
                        Tag<S8080760A> tag2 = FileResourcer.Get().GetSchemaTag<S8080760A>(entry.Unk00.Hash);
                        if (tag2.TagData.Container is not null && tag2.TagData.Container.Hash.GetReferenceHash() == 0x808099EF)
                            AddStrings(FileResourcer.Get().GetFile<LocalizedStrings>(tag2.TagData.Container.Hash));
                    }
                    else if (Strategy.IsPreBL() && entry.Unk00 is not null && entry.Unk00.Hash.GetReferenceHash() == 0x80809A88)
                    {
                        AddStrings(FileResourcer.Get().GetFile<LocalizedStrings>(entry.Unk00.Hash));
                    }
                }
            });
        }
    }

    protected override void Reset()
    {
        _strings.Clear();
        _addedLocalizedStrings.Clear();
        _localizedStringsBias.Clear();
    }

    public string GetString(uint hash)
    {
        return GetString(new StringHash(hash));
    }

    public string GetString(TigerHash hash)
    {
        return GetString(new StringHash(hash));
    }

    public string GetString(StringHash hash)
    {
        if (_strings.TryGetValue(hash, out List<StringBiasView>? sv))
        {
            lock (sv)
            {
                if (!_localizedStringsBias.IsEmpty)
                {
                    StringBiasView bias = sv.Find(s => _localizedStringsBias.Contains(s.ContainerHash));
                    if (!string.IsNullOrEmpty(bias.String))
                    {
                        return bias.String;
                    }
                }

                return FirstByContainer(sv).String;
            }
        }
        else if (Wordlist.Strings.TryGetValue(hash.Hash32, out string value))
            return value;

        return hash;
        //return hash.Reverse();
    }

    // Voxelight cli29: two string containers can hold different text under the same string hash (D1: 'Ishtar Commons' / 'Tower Plaza').  The
    // containers are read on several threads, so the one stored first - which this used to return - changed from run to run, and so did names.
    // Now: the text of the container with the lowest hash (the same every run), or of the first of the given containers that has it.
    static StringBiasView FirstByContainer(List<StringBiasView> sv)
    {
        StringBiasView best = sv[0];
        for (int i = 1; i < sv.Count; i++) if (sv[i].ContainerHash.Hash32 < best.ContainerHash.Hash32) best = sv[i];
        return best;
    }

    /// <summary>Voxelight cli29: the text of a string hash, taken from the first of these containers (in this order) that has it, else as GetString</summary>
    public string GetStringPreferring(StringHash hash, IReadOnlyList<uint> containers)
    {
        if (containers.Count > 0 && _strings.TryGetValue(hash, out List<StringBiasView>? sv))
            lock (sv)
                foreach (uint c in containers)
                    foreach (StringBiasView v in sv)
                        if (v.ContainerHash.Hash32 == c && !string.IsNullOrEmpty(v.String)) return v.String;
        return GetString(hash);
    }

    /// <summary>Voxelight cli42: as GetStringPreferring, but a text found only in one of the `avoid` containers (other maps' own string tables) is not
    /// used: then the lowest container hash of the rest, else the hash itself.  (Shadowkeep: the Tangled Shore showed the Moon's 'Scarlet Keep'.)</summary>
    public string GetStringOwn(StringHash hash, IReadOnlyList<uint> prefer, ISet<uint> avoid)
    {
        if (_strings.TryGetValue(hash, out List<StringBiasView>? sv))
            lock (sv)
            {
                foreach (uint c in prefer)
                    foreach (StringBiasView v in sv)
                        if (v.ContainerHash.Hash32 == c && !string.IsNullOrEmpty(v.String)) return v.String;
                StringBiasView? best = null;
                foreach (StringBiasView v in sv)
                    if (!avoid.Contains(v.ContainerHash.Hash32) && !string.IsNullOrEmpty(v.String) && (best is null || v.ContainerHash.Hash32 < best.Value.ContainerHash.Hash32)) best = v;
                if (best is not null) return best.Value.String;
                return $"{hash}";
            }
        return GetString(hash);
    }

    /// <summary>
    /// Checks if an actual string can be found for the given StringHash
    /// </summary>
    /// <param name="hash"></param>
    /// <returns>true if a real string is found, false if not</returns>
    public bool CheckString(StringHash hash)
    {
        return GetString(hash) != $"{hash}";
    }

    public void AddStrings(LocalizedStrings? localizedStrings)
    {
        if (localizedStrings == null || !_addedLocalizedStrings.TryAdd(localizedStrings.Hash.Hash32, 0))
        {
            return;
        }

        localizedStrings.GetAllStringViews().ForEach(s =>
        {
            List<StringBiasView> sv = _strings.GetOrAdd(s.StringHash, _ => new List<StringBiasView>());     // Voxelight cli29: one list, locked (threads)
            lock (sv)
                sv.Add(new StringBiasView
                {
                    String = s.RawString,
                    ContainerHash = localizedStrings.Hash
                });
        });
    }

    /// <summary>
    /// It's possible for strings to have clashing hashes, so we allow a bias to be added to the lookup
    /// Used with activities as they know what container the strings should come from
    /// </summary>
    public void AddLocalizedStringsBias(LocalizedStrings localizedStrings)
    {
        _localizedStringsBias.Add(localizedStrings.Hash);
    }

    public GlobalStrings(TigerStrategy strategy) : base(strategy)
    {
    }
}
