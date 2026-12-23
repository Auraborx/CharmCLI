using System.Collections.Concurrent;
using Tiger.Schema;

namespace Tiger.Exporters;

// CharmCLI cli36 (Voxelight missing inputs, 2026-11-23): the game's baked vertex AO for each copy of a static model.
// A map's AO tag (SStaticAmbientOcclusion, reached through an SStaticAOResource in one of the bubble's map containers) holds byte buffers with
// one segment per static map data tag (identifier -> start). Each copy has an offset in its tag's segment; a vertex's value is
// buffer[start + offset + vertex index], or buffer[start + offset] for the whole copy when the copy is flagged (entries of the buffer's stride:
// 1 byte for statics; 4 equal bytes for decorators, one entry per decorator copy in instance-buffer order). Charm never wrote it for statics:
// one FBX is shared by every copy, so Voxelight gets the values per copy in <map>_ao.bin, listed per instance in the info.cfg.
public static class VoxelightStaticAO
{
    static readonly ConcurrentDictionary<uint, (byte[] Data, int Stride, Dictionary<ulong, uint> Starts)[]> _cache = new();
    static int _copies, _found, _missing, _outside, _tGroups, _tFound;

    /// <summary>Reads the AO buffers of one AO tag.</summary>
    /// Precondition:  h is an SStaticAmbientOcclusion tag (or anything else: then nothing is read).
    /// Postcondition: returns one (data, stride, identifier -> start) per readable buffer of AO_1 / AO_2 / AO_3; an unreadable one is skipped.
    static (byte[] Data, int Stride, Dictionary<ulong, uint> Starts)[] Load(FileHash h)
    {
        var list = new List<(byte[], int, Dictionary<ulong, uint>)>();
        Tag<SStaticAmbientOcclusion> tag;
        try { tag = FileResourcer.Get().GetSchemaTag<SStaticAmbientOcclusion>(h); }
        catch (Exception e) { Arithmic.Log.Error($"[CharmCLI] vertex AO tag {h}: {e.Message}"); return list.ToArray(); }
        foreach (var ds in new[] { tag.TagData.AO_1, tag.TagData.AO_2, tag.TagData.AO_3 })
        {
            try
            {
                if (ds is null || ds.Value.Buffer is null) continue;
                byte[] data;
                using (TigerReader rd = ds.Value.Buffer.GetReferenceReader()) data = rd.ReadBytes((int)rd.BaseStream.Length);
                var starts = new Dictionary<ulong, uint>();
                foreach (SStaticAmbientOcclusionMappings m in ds.Value.Mappings) starts.TryAdd(m.Identifier, m.Offset);
                int stride = Math.Max(1, (int)ds.Value.Buffer.TagData.Stride);
                list.Add((data, stride, starts));
            }
            catch (Exception) { }   // an empty slot (buffer hash FFFFFFFF) has nothing to read
        }
        return list.ToArray();
    }

    /// <summary>Finds the AO segment of a static map data tag.</summary>
    /// Precondition:  the global scene holds this export's SStaticAOResource items (MapView.ExtractDataTables) or none.
    /// Postcondition: returns the first buffer whose segment list has id, with its stride and that segment's start (in entries);
    ///                (null, 1, 0) when none has it.
    static (byte[]? Data, int Stride, uint Start) Find(ulong id)
    {
        GlobalExporterScene? g = Exporter.Get().GetGlobalScene();
        if (g is null) return (null, 1, 0);
        foreach (SStaticAOResource r in g.GetAllOfType<SStaticAOResource>())
        {
            if (r.MapAO is null || !r.MapAO.IsValid()) continue;
            foreach (var b in _cache.GetOrAdd(r.MapAO.Hash32, _ => Load(r.MapAO)))
                if (b.Starts.TryGetValue(id, out uint s)) return (b.Data, b.Stride, s);
        }
        return (null, 1, 0);
    }

    /// <summary>One copy's AO values, in the order of the vertices in its model's FBX.</summary>
    /// Precondition:  mesh is the copy's static model as exported (parts with a material, as VoxelightFbxWriter writes them), or null for a copy
    ///                with one value (t.AOOne: decorators); t is the copy.
    /// Postcondition: returns (null, 1) when the copy has no AO (not Shadowkeep, no AO resource, values outside the buffer, or no mesh for a
    ///                per-vertex copy); (one byte, stride) when t.AOOne (the entry's first byte); otherwise (one byte per FBX vertex: parts in
    ///                order, each part's VertexIndices in order, stride). Counts are kept for TakeSummary.
    public static (byte[]? Values, int Stride) ForCopy(ExporterMesh? mesh, Transform t)
    {
        if (t.AOId == 0 || (mesh is null && !t.AOOne)) return (null, 1);
        Interlocked.Increment(ref _copies);
        var (data, stride, start) = Find(t.AOId);
        if (data is null) { Interlocked.Increment(ref _missing); return (null, 1); }
        long b = (long)start + t.AOOffset;
        if (t.AOOne)
        {
            if (b * stride >= data.Length) { Interlocked.Increment(ref _outside); return (null, 1); }
            Interlocked.Increment(ref _found); return (new[] { data[b * stride] }, stride);
        }
        var res = new List<byte>();
        foreach (ExporterPart p in mesh!.Parts.Where(p => p.Material != null))
            foreach (uint vi in p.MeshPart.VertexIndices)
            {
                long k = (b + vi) * stride;
                if (k >= data.Length) { Interlocked.Increment(ref _outside); return (null, 1); }
                res.Add(data[k]);
            }
        Interlocked.Increment(ref _found);
        return (res.ToArray(), stride);
    }

    /// <summary>One terrain group's baked AO, in the order of the vertices in its FBX (CharmCLI cli39).</summary>
    /// Precondition:  mesh is a terrain group as exported (TerrainMeshes: ID = its SMapTerrainResource.Identifier, parts with a material in
    ///                VoxelightFbxWriter's order); the game version is Shadowkeep (the terrain vertex shader reads t1[vertex id + the group's offset]).
    /// Postcondition: one byte per FBX vertex, or null when the terrain has no identifier, no AO segment, or values outside the buffer.
    public static byte[]? ForTerrain(ExporterMesh mesh)
    {
        if (mesh.ID is null || Strategy.CurrentStrategy < TigerStrategy.DESTINY2_SHADOWKEEP_2601 || Strategy.CurrentStrategy >= TigerStrategy.DESTINY2_BEYONDLIGHT_3402) return null;
        Interlocked.Increment(ref _tGroups);
        var (data, stride, start) = Find((ulong)mesh.ID);
        if (data is null) return null;
        var res = new List<byte>();
        foreach (ExporterPart p in mesh.Parts.Where(p => p.Material != null))
            foreach (uint vi in p.MeshPart.VertexIndices)
            {
                long k = ((long)start + vi) * stride;
                if (k >= data.Length) return null;
                res.Add(data[k]);
            }
        Interlocked.Increment(ref _tFound);
        return res.ToArray();
    }

    /// <summary>The counts since the last call, as one line, and starts them again.</summary>
    /// Precondition:  none.
    /// Postcondition: returns "copies N, with AO N, no AO segment N, outside the buffer N" (+ "; terrain groups N, with AO N" when there were
    ///                any); counts and cache reset to 0 / empty.
    public static string TakeSummary()
    {
        string s = $"copies {_copies}, with AO {_found}, no AO segment {_missing}, outside the buffer {_outside}"
                   + (_tGroups > 0 ? $"; terrain groups {_tGroups}, with AO {_tFound}" : "");
        _copies = _found = _missing = _outside = _tGroups = _tFound = 0; _cache.Clear();
        return s;
    }
}
