using Newtonsoft.Json;
using Tiger.Schema;

namespace Tiger.Exporters;

// CharmCLI cli47 (Voxelight R228, 2026-12-13): the engine's scope programs - FRAME, VIEW, TRANSPARENT, ... - the TFX programs and constants
// that fill the constant buffers every shader reads from the engine (cb12 View, cb13 Frame, ...). Voxelight guessed those rows (0, a made-up
// camera); with these it runs the game's own programs, per game version (each version's packages have their own).
// Written RAW: each scope tag's bytes, which are self-contained (its arrays are offsets inside the tag), so Voxelight reads every version's
// layout itself (Charm's SScope schema is Witch Queen and later only; Shadowkeep's and D1's layouts are worked out on the Voxelight side). On
// Witch Queen and later Charm's own reading is written next to it ("Parsed"), so the two can be checked against each other.
public static class VoxelightScopes
{
    // CharmCLI cli52 (Voxelight R132): map data entries Charm skips (no reader, or read but not exported) - class, place, first bytes
    static readonly System.Collections.Concurrent.ConcurrentBag<object> _unhandled = new();
    public static void NoteUnhandled(uint cls, MapTransform t, TigerReader r, long at, string name = "")
    {
        try
        {
            byte[] raw = Array.Empty<byte>();
            lock (_unhandled) { if (at > 0 && at < r.BaseStream.Length) { r.Seek(at, SeekOrigin.Begin); raw = r.ReadBytes((int)Math.Min(0x400, r.BaseStream.Length - at)); } }
            _unhandled.Add(new { Class = cls.ToString("X8"), Name = name, Translation = new[] { t.Translation.X, t.Translation.Y, t.Translation.Z }, Rotation = new[] { t.Rotation.X, t.Rotation.Y, t.Rotation.Z, t.Rotation.W }, Raw = Convert.ToBase64String(raw) });
        }
        catch (Exception) { }
    }
    /// <summary>Writes Rendering/Unhandled.json (and empties the list).  Never throws.</summary>
    public static string WriteUnhandled(string saveDir)
    {
        try
        {
            var all = _unhandled.ToArray(); _unhandled.Clear();
            Directory.CreateDirectory(Path.Combine(saveDir, "Rendering"));
            File.WriteAllText(Path.Combine(saveDir, "Rendering", "Unhandled.json"), JsonConvert.SerializeObject(all, Formatting.Indented));
            return $"{all.Length} entries";
        }
        catch (Exception e) { return "failed: " + e.Message; }
    }

    /// <summary>Writes Rendering/Scopes/Scopes.json and one &lt;hash&gt;.bin per scope tag.</summary>
    /// Precondition:  the game's packages are open (Globals initialised for this strategy).
    /// Postcondition: returns a one-line summary; files written under saveDir/Rendering/Scopes. Never throws.
    public static string Write(string saveDir)
    {
        try
        {
            string dir = Path.Combine(saveDir, "Rendering", "Scopes");
            Directory.CreateDirectory(dir);
            var globals = Globals.Get().RenderGlobals;
            var index = new List<object>(); int n = 0, bad = 0, parsedOk = 0;
            foreach (SRenderGlobalPipelines s in globals.TagData.Scopes.Enumerate(globals.GetReader()))
            {
                string name = "";
                try { name = s.Name.Value ?? ""; } catch (Exception) { }
                if (s.Technique is null || s.Technique.IsInvalid()) { index.Add(new { Name = name, Hash = (string?)null }); continue; }
                byte[] data;
                try { data = PackageResourcer.Get().GetFileData(s.Technique); }
                catch (Exception e) { bad++; index.Add(new { Name = name, Hash = s.Technique.ToString(), Error = e.Message }); continue; }
                File.WriteAllBytes(Path.Combine(dir, $"{s.Technique}.bin"), data); n++;
                object? parsed = null;
                if (Strategy.CurrentStrategy >= TigerStrategy.DESTINY2_WITCHQUEEN_6307)
                {
                    try
                    {
                        SScope t = FileResourcer.Get().GetSchemaTag<SScope>(s.Technique).TagData;
                        parsed = new { Pixel = Stage(t.Pixel), Vertex = Stage(t.Vertex) }; parsedOk++;
                    }
                    catch (Exception e) { parsed = new { Error = e.Message }; }
                }
                index.Add(new { Name = name, Hash = s.Technique.ToString(), File = $"{s.Technique}.bin", Bytes = data.Length, Parsed = parsed });
            }
            File.WriteAllText(Path.Combine(dir, "Scopes.json"), JsonConvert.SerializeObject(new
            {
                Game = Strategy.CurrentStrategy.ToString(), RenderGlobals = globals.Hash.ToString(), Scopes = index
            }, Formatting.Indented));
            return $"{n} scope tags written{(parsedOk > 0 ? $" ({parsedOk} also parsed)" : "")}{(bad > 0 ? $", {bad} unreadable" : "")}";
        }
        catch (Exception e) { return "not written: " + e.Message; }
    }

    /// <summary>cli50 (Voxelight R132): the engine's own render pipelines (render globals: deferred lighting, ambient / cubemap volumes, fog, sky,
    /// post-process ...) - each written as a material (Rendering/Pipelines/Materials/&lt;hash&gt;.json + its shaders' bytecode in
    /// Rendering/Pipelines/Shaders, compute shaders as CS_&lt;hash&gt;.dxbc) and listed by name in Rendering/Pipelines/Pipelines.json. Voxelight reads
    /// from them how the game lights a surface (how the light-probe grids are decoded) instead of guessing.</summary>
    /// Precondition:  the packages are open.  Postcondition: a one-line summary; never throws.
    public static string WritePipelines(string saveDir)
    {
        try
        {
            string dir = Path.Combine(saveDir, "Rendering", "Pipelines");
            Directory.CreateDirectory(Path.Combine(dir, "Shaders", "HLSL"));
            var globals = Globals.Get().RenderGlobals;
            var index = new List<object>(); int n = 0, bad = 0;
            foreach (SRenderGlobalPipelines pl in globals.TagData.Pipelines.Enumerate(globals.GetReader()))
            {
                string name = "";
                try { name = pl.Name.Value ?? ""; } catch (Exception) { }
                if (pl.Technique is null || pl.Technique.IsInvalid()) { index.Add(new { Name = name, Hash = (string?)null }); continue; }
                try
                {
                    var m = FileResourcer.Get().GetFile<Tiger.Schema.Shaders.Material>(pl.Technique);
                    m.Export(dir);
                    string? cs = null;
                    try
                    {
                        var c = m.Compute;
                        if (c.Shader != null && c.Shader.Hash.IsValid())
                        {
                            byte[] b = c.Shader.GetBytecode();
                            if (b.Length > 0) { cs = c.Shader.Hash.ToString(); File.WriteAllBytes(Path.Combine(dir, "Shaders", "HLSL", $"CS_{cs}.dxbc"), b); }
                        }
                    }
                    catch (Exception) { }
                    index.Add(new { Name = name, Hash = pl.Technique.ToString(), Compute = cs }); n++;
                }
                catch (Exception e) { bad++; index.Add(new { Name = name, Hash = pl.Technique.ToString(), Error = e.Message }); }
            }
            File.WriteAllText(Path.Combine(dir, "Pipelines.json"), JsonConvert.SerializeObject(new { Game = Strategy.CurrentStrategy.ToString(), Pipelines = index }, Formatting.Indented));
            return $"{n} pipelines written{(bad > 0 ? $", {bad} unreadable" : "")}";
        }
        catch (Exception e) { return "not written: " + e.Message; }
    }

    /// <summary>One stage of a scope as Charm reads it (Witch Queen and later), in the material json's shape.</summary>
    /// Precondition:  d a stage of an SScope read by Charm.  Postcondition: an object (Bytecode, Constants, CBufferSlot, CBuffers) or an error.
    public static object Stage(DynamicStruct<SScopeStage> d)          // (cli64: public - the live scopes reply gives it too)
    {
        try
        {
            SScopeStage st = d.Value;
            return new
            {
                Bytecode = st.TFX_Bytecode.Select(x => x.Value).ToList(),
                Constants = st.TFX_Bytecode_Constants.Select(x => x.Vec).ToList(),
                CBufferSlot = st.CBufferSlot,
                CBuffers = st.GetCBuffer()
            };
        }
        catch (Exception e) { return new { Error = e.Message }; }
    }
}
