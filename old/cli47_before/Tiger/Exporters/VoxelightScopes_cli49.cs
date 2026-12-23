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

    /// <summary>One stage of a scope as Charm reads it (Witch Queen and later), in the material json's shape.</summary>
    /// Precondition:  d a stage of an SScope read by Charm.  Postcondition: an object (Bytecode, Constants, CBufferSlot, CBuffers) or an error.
    static object Stage(DynamicStruct<SScopeStage> d)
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
