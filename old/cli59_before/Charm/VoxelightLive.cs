// CharmCLI cli58 (Voxelight R243): "live" mode - the game's packages served to Voxelight's D3D11 renderer while it runs, no export files.
//   Charm.exe -voxelight live -pipe <name> [-connections N] [-charmconfig <config.json>] [-oodle <folder>]
// It reads the game data with Charm's own reading code (the same calls the export makes), keeps it in memory and answers requests on the
// named pipe \\.\pipe\<name>.  The viewer asks for what it draws by tag hash, as alkahest's AssetManager does (one request per asset,
// several loader connections at once); nothing is written to disk.
//
// stdout: the usual start-up TIME lines, then "READY <cli> <pipe>".  The process ends when its stdin closes (the viewer holds it) or reads "quit".
//
// Protocol: each request is u32 length + UTF-8 JSON {"op": ..., ...}; each reply is u32 length + UTF-8 JSON {"ok": true|false, "error"?, "ms", ...}
// then u32 length + bytes (empty for most JSON-only replies).  Lengths little-endian.  One request at a time per connection.
// Ops (hashes as the export's file names write them: 8 hex digits, FileHash.ToString()):
//   hello                               -> cli, game (Charm's strategy name), packages
//   map      activity, bubble           -> Models {hash: {Parts: [as Raw/Statics/<hash>.json], Instances: [as <map>_info.cfg Instances]}},
//                                          GlobalChannels (as Rendering/GlobalChannels.json), Records (the other map data types seen, counted:
//                                          what later record types - lights, cubemaps, atmosphere, decals, terrain, entities - will be served from)
//   vb | ib  hash                       -> the buffer's bytes (as Raw/Buffers/<hash>.vb|.ib)
//   material hash                       -> Material (as Materials/<hash>.json)
//   shader   hash                       -> the shader's DXBC (as Shaders/HLSL/VS_ | PS_ | CS_<hash>.dxbc)
//   texture  hash                       -> header (Format = DXGI number, Width, Height, Depth, ArraySize, MipCount, Large, Dimension, Srgb)
//                                          + the bytes Charm.Renderer's AssetManager.CreateTexture uploads (Texture.GetRawBytes(true))
//   layouts                             -> InputLayouts (as Rendering/InputLayouts.json)
//   pipelines                           -> Game, Pipelines [{Name, Hash, Compute}] (as Rendering/Pipelines/Pipelines.json); each one's material /
//                                          shaders come from the material / shader ops
//   scopes                              -> Game, Scopes [{Name, Hash}]; each scope tag's bytes from the tag op
//   tag      hash                       -> the tag's own bytes (PackageResourcer.GetFileData)
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;
using Tiger;
using Tiger.Exporters;
using Tiger.Schema;
using Tiger.Schema.Activity;
using Tiger.Schema.Entity;

namespace Charm;

public static partial class VoxelightCli
{
    // what the map op found, kept for the requests that follow: buffers and shaders by hash (as the export's Buf / material code reaches them)
    static readonly ConcurrentDictionary<string, Func<byte[]>> _liveBuffers = new(StringComparer.OrdinalIgnoreCase);
    static readonly ConcurrentDictionary<string, ShaderBytecode> _liveShaders = new(StringComparer.OrdinalIgnoreCase);
    static readonly object _liveMapLock = new();          // one map read at a time (it uses Charm's scene / reader objects)
    static readonly JsonSerializer _liveEnums = JsonSerializer.Create(new JsonSerializerSettings { Converters = { new StringEnumConverter() } });

    static int Live(string[] args)
    {
        string pipe = Arg(args, "pipe") ?? $"voxelight-charm-{Environment.ProcessId}";
        int conns = int.TryParse(Arg(args, "connections"), out int c) && c > 0 ? Math.Min(c, 16) : 4;
        for (int i = 0; i < conns; i++)
            new Thread(() => LiveAccept(pipe, conns)) { IsBackground = true, Name = $"voxelight-live-{i}" }.Start();
        Out($"READY {CliVersion} {pipe}");
        string? line;
        while ((line = Console.In.ReadLine()) != null)
            if (line.Trim() == "quit") break;
        return 0;
    }

    static void LiveAccept(string pipe, int max)
    {
        while (true)
        {
            NamedPipeServerStream s;
            try
            {
                s = new NamedPipeServerStream(pipe, PipeDirection.InOut, max, PipeTransmissionMode.Byte, PipeOptions.None, 1 << 20, 1 << 20);
                s.WaitForConnection();
            }
            catch (Exception e) { Err($"live pipe {pipe}: {e.Message}"); Thread.Sleep(500); continue; }
            try { using (s) LiveServe(s); }
            catch (Exception) { }          // the viewer closed this connection
        }
    }

    static bool ReadAll(Stream s, byte[] b, int n)
    {
        int got = 0;
        while (got < n) { int k = s.Read(b, got, n - got); if (k <= 0) return false; got += k; }
        return true;
    }

    static void LiveServe(Stream s)
    {
        byte[] hdr = new byte[4];
        while (true)
        {
            if (!ReadAll(s, hdr, 4)) return;
            int n = BitConverter.ToInt32(hdr, 0);
            if (n <= 0 || n > (64 << 20)) return;
            byte[] req = new byte[n];
            if (!ReadAll(s, req, n)) return;
            Stopwatch sw = Stopwatch.StartNew();
            JObject reply; byte[] bin = Array.Empty<byte>();
            try
            {
                JObject q = JObject.Parse(Encoding.UTF8.GetString(req));
                (reply, bin) = LiveOp(q);
                reply["ok"] = true;
            }
            catch (Exception e) { reply = new JObject { ["ok"] = false, ["error"] = e.GetType().Name + ": " + e.Message }; bin = Array.Empty<byte>(); }
            reply["ms"] = Math.Round(sw.Elapsed.TotalMilliseconds, 2);
            byte[] js = Encoding.UTF8.GetBytes(reply.ToString(Formatting.None));
            s.Write(BitConverter.GetBytes(js.Length), 0, 4); s.Write(js, 0, js.Length);
            s.Write(BitConverter.GetBytes(bin.Length), 0, 4); if (bin.Length > 0) s.Write(bin, 0, bin.Length);
            s.Flush();
        }
    }

    // the hash as the list / file names print it (Hash32 in hex) - NOT new FileHash(string), which swaps the bytes of text ending in 80 / 81 (see Export)
    static FileHash LiveHash(JObject q, string key = "hash")
    {
        string t = (string?)q[key] ?? throw new ArgumentException($"'{key}' is needed");
        if (!uint.TryParse(t, NumberStyles.HexNumber, null, out uint h)) throw new ArgumentException($"bad hash {key}: {t}");
        return new FileHash(h);
    }

    static (JObject, byte[]) LiveOp(JObject q)
    {
        string op = ((string?)q["op"] ?? "").ToLowerInvariant();
        switch (op)
        {
            case "hello":
                return (new JObject
                {
                    ["cli"] = CliVersion, ["game"] = Strategy.CurrentStrategy.ToString(),
                    ["packages"] = TigerInstance.GetSubsystem<ConfigSubsystem>().GetPackagesPath(Strategy.CurrentStrategy)
                }, Array.Empty<byte>());

            case "map": return (LiveMap(q), Array.Empty<byte>());

            case "vb":
            case "ib":
            {
                FileHash h = LiveHash(q);
                if (_liveBuffers.TryGetValue(h.ToString() + "." + op, out var data)) return (new JObject(), data());
                byte[] b = op == "vb" ? FileResourcer.Get().GetFile<VertexBuffer>(h).GetReferenceData() : FileResourcer.Get().GetFile<IndexBuffer>(h).GetReferenceData();
                return (new JObject(), b);
            }

            case "material":
            {
                FileHash h = LiveHash(q);
                var m = FileResourcer.Get().GetFile<Tiger.Schema.Shaders.Material>(h);
                object json = m.BuildJson(null);
                foreach (Func<ShaderBytecode?> sh in new Func<ShaderBytecode?>[] { () => m.Vertex.Shader, () => m.Pixel.Shader, () => m.Compute.Shader })
                {
                    try { ShaderBytecode? b = sh(); if (b != null && b.Hash.IsValid()) _liveShaders[b.Hash.ToString()] = b; }
                    catch (Exception) { }          // (a stage the material does not have)
                }
                return (new JObject { ["Material"] = JToken.FromObject(json, _liveEnums) }, Array.Empty<byte>());
            }

            case "shader":
            {
                FileHash h = LiveHash(q);
                ShaderBytecode b = _liveShaders.TryGetValue(h.ToString(), out var known) ? known : FileResourcer.Get().GetFile<ShaderBytecode>(h);
                byte[] code = b.GetBytecode();
                if (code.Length == 0) throw new InvalidDataException($"shader {h}: no bytecode");
                return (new JObject(), code);
            }

            case "texture":
            {
                FileHash h = LiveHash(q);
                if (h.CheckRedacted()) throw new InvalidDataException($"texture {h} is redacted");
                Texture t = FileResourcer.Get().GetFile<Texture>(h);
                // as Charm.Renderer's AssetManager.CreateTexture: the format / size from the header, the bytes with the mips when the texture has them
                return (new JObject
                {
                    ["Format"] = (int)t.TagData.GetFormat(), ["Width"] = t.TagData.Width, ["Height"] = t.TagData.Height, ["Depth"] = t.TagData.Depth,
                    ["ArraySize"] = t.TagData.ArraySize, ["MipCount"] = t.TagData.MipCount, ["Large"] = t.TagData.LargeTextureBuffer != null,
                    ["Dimension"] = t.GetDimension().ToString(), ["Srgb"] = t.IsSrgb()
                }, t.GetRawBytes(true));
            }

            case "layouts":
                return (new JObject { ["InputLayouts"] = JToken.Parse(JsonConvert.SerializeObject(Globals.Get().InputLayouts)) }, Array.Empty<byte>());

            case "pipelines":
            {
                var globals = Globals.Get().RenderGlobals;
                var list = new JArray();
                foreach (SRenderGlobalPipelines pl in globals.TagData.Pipelines.Enumerate(globals.GetReader()))
                {
                    string name = "";
                    try { name = pl.Name.Value ?? ""; } catch (Exception) { }
                    if (pl.Technique is null || pl.Technique.IsInvalid()) { list.Add(new JObject { ["Name"] = name, ["Hash"] = null }); continue; }
                    string? cs = null;
                    try
                    {
                        var m = FileResourcer.Get().GetFile<Tiger.Schema.Shaders.Material>(pl.Technique);
                        var c = m.Compute;
                        if (c.Shader != null && c.Shader.Hash.IsValid()) { cs = c.Shader.Hash.ToString(); _liveShaders[cs] = c.Shader; }
                    }
                    catch (Exception) { }
                    list.Add(new JObject { ["Name"] = name, ["Hash"] = pl.Technique.ToString(), ["Compute"] = cs });
                }
                return (new JObject { ["Game"] = Strategy.CurrentStrategy.ToString(), ["Pipelines"] = list }, Array.Empty<byte>());
            }

            case "scopes":
            {
                var globals = Globals.Get().RenderGlobals;
                var list = new JArray();
                foreach (SRenderGlobalPipelines s in globals.TagData.Scopes.Enumerate(globals.GetReader()))
                {
                    string name = "";
                    try { name = s.Name.Value ?? ""; } catch (Exception) { }
                    list.Add(new JObject { ["Name"] = name, ["Hash"] = s.Technique is null || s.Technique.IsInvalid() ? null : s.Technique.ToString() });
                }
                return (new JObject { ["Game"] = Strategy.CurrentStrategy.ToString(), ["RenderGlobals"] = globals.Hash.ToString(), ["Scopes"] = list }, Array.Empty<byte>());
            }

            case "tag":
                return (new JObject(), PackageResourcer.Get().GetFileData(LiveHash(q)));

            default:
                throw new ArgumentException($"unknown op '{op}'");
        }
    }

    // ---- map: the bubble's statics as the export reads them (MapView.ExtractDataTables: StaticMap.LoadIntoExporterScene, every game version)
    // and its global channels as the export's entity half finds them (ActivityMapEntityView: map entities without geometry, component S80809479).
    static JObject LiveMap(JObject q)
    {
        FileHash act = LiveHash(q, "activity");
        string bub = (string?)q["bubble"] ?? throw new ArgumentException("'bubble' is needed");
        lock (_liveMapLock)
        {
            Stopwatch sw = Stopwatch.StartNew();
            IActivity a = FileResourcer.Get().GetFileInterface<IActivity>(act);
            List<Bubble> bubbles = Bubbles(a, a.FileHash).Where(b => b.ChildMapReference is not null).ToList();
            int bi = bubbles.FindIndex(b => b.ChildMapReference.Hash.ToString().Equals(bub, StringComparison.OrdinalIgnoreCase));
            if (bi < 0) throw new ArgumentException($"no bubble {bub} in activity {act}");
            Tag<SBubbleDefinition> def = FileResourcer.Get().GetSchemaTag<SBubbleDefinition>(bubbles[bi].ChildMapReference.Hash);

            var scene = new ExporterScene { Name = bub, Type = ExportType.Statics, DataType = DataExportType.Map };     // not registered: never exported
            var components = new ConcurrentBag<EntityComponent>();
            var records = new ConcurrentDictionary<string, int>();
            var tables = new List<SMapDataTableEntry>();
            foreach (var m in def.TagData.MapResources)
            {
                if (m.MapContainer is null) continue;
                foreach (SMapDataTableEntry t in m.MapContainer.TagData.MapDataTables)
                    if (t.MapDataTable is not null) tables.Add(t);
            }
            Parallel.ForEach(tables, data =>             // tables on several cores, entries in order (as ExtractDataTables)
            {
                foreach (var entry in data.MapDataTable.TagData.DataEntries)
                {
                    object? res;
                    try { res = entry.DataResource.GetValue(data.MapDataTable.GetReader()); }
                    catch (Exception) { records.AddOrUpdate("(unreadable)", 1, (_, n) => n + 1); continue; }
                    switch (res)
                    {
                        case SStaticMapDataResource staticMapResource:
                            staticMapResource.StaticMapParent?.Load();
                            if (staticMapResource.StaticMapParent is null) break;
                            staticMapResource.StaticMapParent.TagData.StaticMap.LoadIntoExporterScene(scene);
                            records.AddOrUpdate("Statics", 1, (_, n) => n + 1);
                            break;
                        default:
                            records.AddOrUpdate(res?.GetType().Name ?? "(none)", 1, (_, n) => n + 1);
                            break;
                    }
                    try { LiveGlobalChannelComponents(entry, components); } catch (Exception) { }
                }
            });
            double tRead = sw.Elapsed.TotalSeconds;

            var models = new JObject();
            int nParts = 0, nCopies = 0;
            foreach (ExporterMesh mesh in scene.StaticMeshes)
            {
                if (mesh.Parts.Count == 0 || models.ContainsKey(mesh.Hash)) continue;
                List<object> parts = VoxelightRawExporter.Parts(mesh, (h, ext, data) => { _liveBuffers[h + "." + ext] = data; return h; });
                if (parts.Count == 0) continue;
                var inst = new JArray();
                if (scene.StaticMeshInstances.TryGetValue(mesh.Hash, out List<Transform>? list))
                    lock (list)
                        foreach (Transform t in list)
                        {
                            inst.Add(new JObject      // as MetadataScene's JsonInstance (Translation, Rotation = the quaternion, Scale); AO left for R239
                            {
                                ["Translation"] = new JArray(t.Position.X, t.Position.Y, t.Position.Z),
                                ["Rotation"] = new JArray(t.Quaternion.X, t.Quaternion.Y, t.Quaternion.Z, t.Quaternion.W),
                                ["Scale"] = new JArray(t.Scale.X, t.Scale.Y, t.Scale.Z),
                                ["AOId"] = t.AOId.ToString("X16"), ["AOOffset"] = t.AOOffset, ["AOOne"] = t.AOOne
                            });
                            nCopies++;
                        }
                models[mesh.Hash] = new JObject { ["Parts"] = JArray.FromObject(parts), ["Instances"] = inst };
                nParts += parts.Count;
            }

            JToken channels;
            try { channels = JToken.Parse(JsonConvert.SerializeObject(GlobalExporter.BuildGlobalChannels(components, null))); }
            catch (Exception e) { channels = new JObject { ["_error"] = e.Message }; }
            Out($"TIME {sw.Elapsed.TotalSeconds:F1} live map {bub}: {models.Count} models, {nParts} parts, {nCopies} copies ({tRead:F1} s reading)");
            return new JObject
            {
                ["Game"] = Strategy.CurrentStrategy.ToString(), ["Bubble"] = bub, ["Models"] = models, ["GlobalChannels"] = channels,
                ["Records"] = JObject.FromObject(records.OrderBy(kv => kv.Key).ToDictionary(kv => kv.Key, kv => kv.Value))
            };
        }
    }

    // the export's way (ActivityMapEntityView.ExportFull): a map entity without geometry whose component S80809479 holds a global channel program
    static void LiveGlobalChannelComponents(SMapDataEntry entry, ConcurrentBag<EntityComponent> into)
    {
        Entity entity = FileResourcer.Get().GetFile<Entity>(entry.Entity.Hash);
        if (entity is null || entity.HasGeometry()) return;
        foreach (FileHash? resourceHash in entity.Components)
        {
            EntityComponent resource = FileResourcer.Get().GetFile<EntityComponent>(resourceHash);
            if (resource.TagData.Unk10.GetValue(resource.GetReader()) is not S80809479) continue;
            var a = (S80808179)resource.TagData.Unk18.GetValue(resource.GetReader());
            DynamicArray<S808091F1> b = a.Array1;
            b.AddRange(a.Array2);
            foreach (S808091F1 c in b)
                if (c.Unk10.GetValue(resource.GetReader()) is S808091D1) { into.Add(resource); break; }
        }
    }
}
