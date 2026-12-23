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
//                                          GlobalChannels (as Rendering/GlobalChannels.json), Records (every map data type seen, counted),
//                                          cli59: Rendering {Atmosphere, LensFlares, Cubemaps, Lights, Decals} - Rendering/<name>.json as the export's
//                                          GlobalExporter writes them (lights incl. shadowing lights, the day cycle in Atmosphere); their textures and
//                                          techniques come from the texture / material ops.  Still to come: terrain, decorators, entities (cli65: sky objects - SkyObjects).
//                                          cli60: LightRecords [{Kind: light | shadowing, Tag, Index, Raw (base64: the game's light record, as alkahest
//                                          reads SLight / SShadowingLight), Rotation, Translation (the light's node), Shading (its lighting technique,
//                                          read by Charm for this game version)}] - what alkahest's deferred light pass draws from.
//   material                            -> cli60: + RenderStatesRaw (the technique's own state selection, as alkahest's StateSelection)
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
using Tiger.Schema.Shaders;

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
        Globals.LiveShadowStage = true;          // cli63: the statics' ShadowGenerate parts in the live map too (alkahest's shadow maps)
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
                int states = 0; try { states = m.RenderStates.Raw(); } catch (Exception) { }
                JObject reply = new JObject { ["Material"] = JToken.FromObject(json, _liveEnums), ["RenderStatesRaw"] = states };
                // cli72 diag (R261): the real cb0 size for the vertex stage - is the material's Vector4Container the full 48 rows the decorator
                // VS declares (CB0[48]), or is CharmCLI only sending the 8-row inline fallback? (decorator collapse root-cause check)
                try
                {
                    var vs = m.Vertex;
                    JObject dg = new JObject
                    {
                        ["V4CValid"] = vs.Vector4Container.IsValid(),
                        ["V4CHash"] = vs.Vector4Container.IsValid() ? vs.Vector4Container.ToString() : null,
                        ["InlineCBuffersCount"] = vs.CBuffers.Count,
                        ["GetCBuffer0Count"] = vs.GetCBuffer0().Count,
                        ["BufferSlot"] = vs.BufferSlot
                    };
                    if (vs.Vector4Container.IsValid())
                    {
                        try { dg["V4CRowCount"] = vs.GetVec4Container().Count; } catch (Exception e2) { dg["V4CErr"] = e2.Message; }
                    }
                    reply["_VertexCB0Diag"] = dg;
                }
                catch (Exception e) { reply["_VertexCB0Diag"] = new JObject { ["err"] = e.Message }; }
                // cli61: the compute stage too (BuildJson writes vertex + pixel only) - Charm.Renderer MaterialData binds it for compute pipelines
                // (uber_depth_default ...): its shader hash, cbuffer 0, TFX program + constants, samplers and textures, as the pixel stage's json
                try
                {
                    reply["BindMode"] = m.BindMode.ToString();
                    SMaterialShader c = m.Compute;
                    if (c.Shader != null)
                    {
                        var samp = new JObject(); int i = 0;
                        foreach (var s in c.Samplers)
                        {
                            DirectXSampler? ds = s.GetSampler();
                            if (ds != null && ds.Hash.GetFileMetadata().Type == 34) samp[(i + 1).ToString()] = JToken.FromObject(ds.Sampler, _liveEnums);
                            i++;
                        }
                        var tex = new JObject();
                        foreach (STextureTag t in c.EnumerateTextures())
                        {
                            if (t.Texture is null || t.Texture.Hash.CheckRedacted()) continue;
                            tex[((int)t.TextureIndex).ToString()] = new JObject
                            {
                                ["Hash"] = t.Texture.Hash.ToString(), ["Colorspace"] = t.Texture.IsSrgb() ? "sRGB" : "Non-Color",
                                ["Dimension"] = t.Texture.GetDimension().GetEnumDescription()
                            };
                        }
                        reply["ComputeStage"] = new JObject
                        {
                            ["Hash"] = c.Shader.Hash.ToString(),          // (the hex string, as the other stages give it)
                            ["CBuffers"] = JToken.FromObject(c.GetCBuffer0(), _liveEnums),
                            ["Bytecode"] = new JArray(c.TFX_Bytecode.Select(x => (int)x.Value)),
                            ["Constants"] = JToken.FromObject(c.TFX_Bytecode_Constants.Select(x => x.Vec).ToList(), _liveEnums),
                            ["Samplers"] = samp, ["Textures"] = tex
                        };
                    }
                }
                catch (Exception) { }          // (no compute stage)
                return (reply, Array.Empty<byte>());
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

            case "lookups":
            {
                // cli63: the engine's global lookup textures (Globals.RenderGlobals Textures) - Charm.Renderer ExternFrame / alkahest Frame bind them at
                // 0xA8 SpecularLobeLookup, 0xB0 SpecularLobeLookup3D, 0xB8 SpecularTintLookup, 0xC0 IridescenceLookup
                var t = Globals.Get().RenderGlobals.TagData.Textures.TagData;
                string H(Texture? x) => x is null ? "" : x.Hash.ToString();
                return (new JObject
                {
                    ["SpecularLobeLookup"] = H(t.SpecularLobeLookup), ["SpecularLobeLookup3D"] = H(t.SpecularLobeLookup3D),
                    ["SpecularTintLookup"] = H(t.SpecularTintLookup), ["IridescenceLookup"] = H(t.IridescenceLookup)
                }, Array.Empty<byte>());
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
                    var e = new JObject { ["Name"] = name, ["Hash"] = s.Technique is null || s.Technique.IsInvalid() ? null : s.Technique.ToString() };
                    // cli64: each scope's stages as the export's Scopes.json "Parsed" (Witch Queen and later: Charm's SScope) - the viewer runs them
                    if (s.Technique != null && !s.Technique.IsInvalid() && Strategy.CurrentStrategy >= TigerStrategy.DESTINY2_WITCHQUEEN_6307)
                    {
                        try
                        {
                            SScope t = FileResourcer.Get().GetSchemaTag<SScope>(s.Technique).TagData;
                            e["Parsed"] = JToken.FromObject(new { Pixel = VoxelightScopes.Stage(t.Pixel), Vertex = VoxelightScopes.Stage(t.Vertex) }, _liveEnums);
                        }
                        catch (Exception x) { e["Parsed"] = new JObject { ["Error"] = x.Message }; }
                    }
                    list.Add(e);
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
            var entities = new ExporterScene { Name = bub + "_Entities", Type = ExportType.Entities, DataType = DataExportType.Map };   // (decals / lens flares take one)
            Exporter.Get().Reset();                       // cli59: the global scene gets this map's lights, cubemaps, atmosphere, decals (as the export's entity half)
            GlobalExporterScene globalScene = Exporter.Get().GetOrCreateGlobalScene();
            var components = new ConcurrentBag<EntityComponent>();
            var records = new ConcurrentDictionary<string, int>();
            var lightRecords = new ConcurrentBag<JObject>();
            var skyObjects = new ConcurrentBag<(EntityModel Model, Transform T)>();          // cli65
            var terrains = new ConcurrentBag<SMapTerrainResource>();          // cli67
            var mapAOs = new ConcurrentBag<FileHash>();          // cli74: the map's baked AO tags
            var decorators = new ConcurrentBag<Decorator>();          // cli70: collected and sent as RAW instanced data (not baked copies), as alkahest decorators.rs draws them
            var mapEntities = new ConcurrentBag<SMapDataEntry>();          // cli66: entries whose entity has geometry (as the export's ExtractDataTables)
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
                    try { if (entry.Entity is not null && FileResourcer.Get().GetFile<Entity>(entry.Entity.Hash).HasGeometry()) mapEntities.Add(entry); }
                    catch (Exception) { records.AddOrUpdate("(entity unreadable)", 1, (_, n) => n + 1); }
                    switch (res)
                    {
                        case SStaticMapDataResource staticMapResource:
                            staticMapResource.StaticMapParent?.Load();
                            if (staticMapResource.StaticMapParent is null) break;
                            staticMapResource.StaticMapParent.TagData.StaticMap.LoadIntoExporterScene(scene);
                            records.AddOrUpdate("Statics", 1, (_, n) => n + 1);
                            break;
                        case SMapTerrainResource terrainResource:          // cli67: as alkahest loaders/map.rs (D2Class_7D6C8080 -> TerrainPatches)
                            if (terrainResource.Terrain is not null) terrains.Add(terrainResource);
                            records.AddOrUpdate(nameof(SMapTerrainResource), 1, (_, n) => n + 1);
                            break;
                        case SMapSkyObjectsResource skyResource:          // cli65: as Charm.Renderer RenderWorld.CreateSkyObjects
                            LiveSkyObjects(skyResource, skyObjects);
                            records.AddOrUpdate(nameof(SMapSkyObjectsResource), 1, (_, n) => n + 1);
                            break;
                        case SDecoratorMapResource decorator:          // cli70: decorators are INSTANCED - collect them and send the raw instance buffer + base models + speedtree constants (viewer draws instanced, as alkahest). Baking copies (cli68/69) drew nothing: the instanced shader needs the per-instance stream.
                            decorator.Decorator?.Load();
                            if (decorator.Decorator is not null) decorators.Add(decorator.Decorator);
                            records.AddOrUpdate(nameof(SDecoratorMapResource), 1, (_, n) => n + 1);
                            break;
                        case SMapWaterDecal waterDecal:
                            if (waterDecal.Model is not null) { WaterDecals water = new(waterDecal) { Transform = entry.Transfrom }; lock (scene) water.LoadIntoExporter(scene); }
                            records.AddOrUpdate(nameof(SMapWaterDecal), 1, (_, n) => n + 1);
                            break;
                        case SStaticAOResource aoResource:          // cli74: baked AO of the statics + terrain (alkahest MapStaticAO)
                            if (aoResource.MapAO is not null && aoResource.MapAO.IsValid()) mapAOs.Add(aoResource.MapAO);
                            records.AddOrUpdate(nameof(SStaticAOResource), 1, (_, n) => n + 1);
                            break;
                        case SMapRoadDecalsResource roadDecals:
                            roadDecals.RoadDecals?.Load();
                            if (roadDecals.RoadDecals is not null) { lock (scene) roadDecals.RoadDecals.LoadIntoExporter(scene); }
                            records.AddOrUpdate(nameof(SMapRoadDecalsResource), 1, (_, n) => n + 1);
                            break;
                        default:
                            if (!LiveGlobalRecord(res, entry, globalScene, entities, lightRecords)) { records.AddOrUpdate(res?.GetType().Name ?? "(none)", 1, (_, n) => n + 1); break; }
                            records.AddOrUpdate(res!.GetType().Name, 1, (_, n) => n + 1);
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

            var sky = new JObject();          // cli65: the sky objects, as Models (Parts as the statics', Instances with the full scale) - Charm.Renderer draws them as rigid models
            int nSkyParts = 0, nSkyCopies = 0;
            foreach (var g in skyObjects.GroupBy(x => x.Model.Hash.ToString()))
            {
                EntityModel model = g.First().Model;
                var mesh = new ExporterMesh(model.Hash);
                List<DynamicMeshPart> dparts = model.Load(ExportDetailLevel.MostDetailed, null);
                for (int i = 0; i < dparts.Count; i++) mesh.AddPart(model.Hash, dparts[i], i);
                List<object> parts = VoxelightRawExporter.Parts(mesh, (h, ext, data) => { _liveBuffers[h + "." + ext] = data; return h; });
                var inst = new JArray();
                foreach (var (_, t) in g)
                {
                    inst.Add(new JObject
                    {
                        ["Translation"] = new JArray(t.Position.X, t.Position.Y, t.Position.Z),
                        ["Rotation"] = new JArray(t.Quaternion.X, t.Quaternion.Y, t.Quaternion.Z, t.Quaternion.W),
                        ["Scale"] = new JArray(t.Scale.X, t.Scale.Y, t.Scale.Z)
                    });
                    nSkyCopies++;
                }
                sky[g.Key] = new JObject { ["Parts"] = JArray.FromObject(parts), ["Instances"] = inst };
                nSkyParts += parts.Count;
            }

            // cli66: the map's entities with geometry, as Charm.Renderer draws an entity (CharmRenderer.LoadEntity + RenderObject.Create): the entity's
            // model parts (LoadModel, MostDetailed, LoadLevel.Full) and its physics model's skinned parts, then each child with a model, offset by
            // the child model's TranslationOffset / RotationOffset; the copy's transform from the map entry (translation, rotation, scale = translation.w,
            // as Exporter.AddMapEntity)
            var ents = new JObject();
            int nEntParts = 0, nEntCopies = 0;
            foreach (SMapDataEntry entry in mapEntities)
            {
                Entity baseEnt = FileResourcer.Get().GetFile<Entity>(entry.Entity.Hash);
                var list = new List<(Entity E, bool Child)> { (baseEnt, false) };
                try { list.AddRange(baseEnt.GetEntityChildren().Select(c => (c, true))); } catch (Exception) { }
                foreach (var (ent, child) in list)
                {
                    if (ent.Model is null) continue;
                    string key = ent.Hash.ToString();
                    if (!ents.ContainsKey(key))
                    {
                        var parts = new JArray();
                        try { foreach (DynamicMeshPart p in ent.LoadModel(ExportDetailLevel.MostDetailed, LoadLevel.Full)) { var j = LiveEntityPart(p, false); if (j is not null) parts.Add(j); } } catch (Exception) { }
                        try { if (ent.PhysicsModel is not null) foreach (DynamicMeshPart p in ent.LoadPhysicsModel(ExportDetailLevel.MostDetailed, LoadLevel.Full)) { var j = LiveEntityPart(p, true); if (j is not null) parts.Add(j); } } catch (Exception) { }
                        ents[key] = new JObject { ["Parts"] = parts, ["Instances"] = new JArray() };
                        nEntParts += parts.Count;
                    }
                    var t = entry.Transfrom;
                    var pos = new System.Numerics.Vector3(t.Translation.X, t.Translation.Y, t.Translation.Z);
                    var rot = new System.Numerics.Quaternion(t.Rotation.X, t.Rotation.Y, t.Rotation.Z, t.Rotation.W);
                    if (child)
                    {
                        var ot = ent.Model.TranslationOffset; var orr = ent.Model.RotationOffset;          // RenderObject.TransformOffset, as UpdateRigidModelScope applies it
                        pos += new System.Numerics.Vector3(ot.X, ot.Y, ot.Z);
                        rot = rot * new System.Numerics.Quaternion(orr.X, orr.Y, orr.Z, orr.W);
                    }
                    ((JArray)ents[key]!["Instances"]!).Add(new JObject
                    {
                        ["Translation"] = new JArray(pos.X, pos.Y, pos.Z), ["Rotation"] = new JArray(rot.X, rot.Y, rot.Z, rot.W),
                        ["Scale"] = new JArray(t.Translation.W, t.Translation.W, t.Translation.W), ["WorldID"] = entry.WorldID.ToString("X16"), ["Child"] = child
                    });
                    nEntCopies++;
                }
            }

            // cli68: decorators + water + road decals. Their Charm loaders (LoadIntoExporter into scene) bake instances into scene.Entities via
            // AddMapModelParts(DynamicMeshPart) + scene.EntityInstances. Serialize them into Models (the viewer draws them as statics - their own
            // materials carry the render stage, so water / foliage land in the right pass), as the sky-objects block does.
            int nMapParts = 0, nMapCopies = 0;
            foreach (ExporterEntity ee in scene.Entities)
            {
                ExporterMesh mesh = ee.Mesh;
                string key = mesh.Hash;
                if (mesh.Parts.Count == 0 || models.ContainsKey(key)) continue;
                List<object> parts = VoxelightRawExporter.Parts(mesh, (h, ext, data) => { _liveBuffers[h + "." + ext] = data; return h; });
                if (parts.Count == 0) continue;
                var inst = new JArray();
                if (scene.EntityInstances.TryGetValue(key, out List<Transform>? list))
                    lock (list)
                        foreach (Transform t in list)
                        {
                            inst.Add(new JObject
                            {
                                ["Translation"] = new JArray(t.Position.X, t.Position.Y, t.Position.Z),
                                ["Rotation"] = new JArray(t.Quaternion.X, t.Quaternion.Y, t.Quaternion.Z, t.Quaternion.W),
                                ["Scale"] = new JArray(t.Scale.X, t.Scale.Y, t.Scale.Z)
                            });
                            nMapCopies++;
                        }
                models[key] = new JObject { ["Parts"] = JArray.FromObject(parts), ["Instances"] = inst, ["MapRigid"] = true };          // cli74: an EntityModel (cb1 = the rigid model), not a static
                nMapParts += parts.Count;
            }

            // cli70: decorators as raw instanced data (alkahest decorators.rs): per decorator, its base models (parts + speedtree cbuffer rows), the raw
            // instance buffer + stride, the instance ranges (one model per range, LOD), and the placement constants (S80806C9F -> speedtree_placements extern).
            var decoratorsOut = new JArray();
            int nDecModels = 0, nDecInst = 0;
            foreach (Decorator d in decorators)
            {
                try
                {
                    var modelsArr = new JArray();
                    foreach (S80806CB1 cb1 in d.TagData.DecoratorModels)
                    {
                        var mt = cb1.DecoratorModel; mt?.Load(); S80806CB2 m = mt.TagData;
                        if (m.Model is null) { modelsArr.Add(new JObject { ["Parts"] = new JArray() }); continue; }
                        var mesh = new ExporterMesh(m.Model.Hash);
                        List<DynamicMeshPart> dparts = m.Model.Load(ExportDetailLevel.MostDetailed, null);
                        for (int i = 0; i < dparts.Count; i++) mesh.AddPart(m.Model.Hash, dparts[i], i);
                        List<object> parts = VoxelightRawExporter.Parts(mesh, (h, ext, data) => { _liveBuffers[h + "." + ext] = data; return h; });
                        var stcb = new JArray();
                        try { m.SpeedTreeData?.Load(); if (m.SpeedTreeData is not null && m.SpeedTreeData.TagData.Unk08.Count > 0) { var r = m.SpeedTreeData.TagData.Unk08[0]; foreach (var v in new[] { r.Unk00, r.Unk10, r.Unk20, r.Unk30, r.Unk40 }) stcb.Add(new JArray(v.X, v.Y, v.Z, v.W)); } } catch (Exception) { }
                        // cli74: every mesh of a tree has its own rows (Charm Decorator.LoadIntoExporter: SpeedTreeData.Unk08[part.MeshIndex]) - trunk, leaves, billboard
                        var stAll = new JArray();
                        try { if (m.SpeedTreeData is not null) foreach (var r in m.SpeedTreeData.TagData.Unk08) { var rows = new JArray(); foreach (var v in new[] { r.Unk00, r.Unk10, r.Unk20, r.Unk30, r.Unk40 }) rows.Add(new JArray(v.X, v.Y, v.Z, v.W)); stAll.Add(rows); } } catch (Exception) { }
                        modelsArr.Add(new JObject { ["Hash"] = m.Model.Hash.ToString(), ["Parts"] = JArray.FromObject(parts), ["SpeedtreeCB"] = stcb, ["SpeedtreeMeshes"] = stAll, ["Unk30"] = m.Unk30?.Hash.ToString() });
                        nDecModels++;
                    }
                    var ranges = new JArray();
                    foreach (SInt32 r in d.TagData.InstanceRanges) ranges.Add(r.Value);
                    d.TagData.BufferData?.Load();
                    var bd = d.TagData.BufferData.TagData;
                    var ib = bd.InstanceBuffer;
                    var placements = new JArray();
                    try { bd.Unk14?.Load(); var pc = bd.Unk14.TagData; foreach (var v in new[] { pc.Unk00, pc.Unk10, pc.Unk20, pc.Unk30, pc.Unk40, pc.Unk50 }) placements.Add(new JArray(v.X, v.Y, v.Z, v.W)); } catch (Exception) { }
                    int stride = (int)ib.TagData.Stride; byte[] instBytes = ib.GetReferenceData();
                    _liveBuffers[ib.Hash + ".vb"] = () => instBytes;
                    decoratorsOut.Add(new JObject
                    {
                        ["Models"] = modelsArr, ["Ranges"] = ranges, ["Placements"] = placements,
                        ["InstanceBuffer"] = ib.Hash.ToString(), ["InstanceStride"] = stride, ["InstanceCount"] = stride > 0 ? instBytes.Length / stride : 0
                    });
                    nDecInst += stride > 0 ? instBytes.Length / stride : 0;
                }
                catch (Exception e) { records.AddOrUpdate("(decorator error) " + e.Message, 1, (_, n) => n + 1); }
            }

            // cli67: terrain as alkahest's TerrainPatches reads STerrain: vertex0 / vertex1 / index = Vertices1 / Vertices2 / Indices1, the offset unk30,
            // each mesh group's texcoord transform (unk20) and dyemap, the parts of detail level 0 (technique, index start / count, group)
            var terrainOut = new JObject();
            int nTerrainParts = 0;
            foreach (SMapTerrainResource tr in terrains)
            {
                Terrain terrain = tr.Terrain; terrain.Load();
                STerrain t = terrain.TagData;
                if (t.Vertices1 is null || t.Vertices2 is null || t.Indices1 is null) continue;
                string Buf(string h, string ext, Func<byte[]> data) { _liveBuffers[h + "." + ext] = data; return h; }
                var groups = new JArray();
                foreach (SMeshGroup g in t.MeshGroups) groups.Add(new JObject { ["TexcoordTransform"] = new JArray(g.Unk20.X, g.Unk20.Y, g.Unk20.Z, g.Unk20.W), ["Dyemap"] = g.Dyemap?.Hash.ToString() });
                var parts = new JArray();
                foreach (STerrainPart part in t.StaticParts)
                {
                    if (part.DetailLevel != 0 || part.Material is null) continue;
                    parts.Add(new JObject
                    {
                        ["IB"] = Buf(t.Indices1.Hash.ToString(), "ib", () => t.Indices1.GetReferenceData()), ["IB32"] = t.Indices1.TagData.Is32Bit,
                        ["VB0"] = Buf(t.Vertices1.Hash.ToString(), "vb", () => t.Vertices1.GetReferenceData()), ["VB0Stride"] = (int)t.Vertices1.TagData.Stride, ["VB0Type"] = (int)t.Vertices1.TagData.Type,
                        ["VB1"] = Buf(t.Vertices2.Hash.ToString(), "vb", () => t.Vertices2.GetReferenceData()), ["VB1Stride"] = (int)t.Vertices2.TagData.Stride, ["VB1Type"] = (int)t.Vertices2.TagData.Type,
                        ["IndexOffset"] = part.IndexOffset, ["IndexCount"] = (int)part.IndexCount, ["Topology"] = "strip", ["Layout"] = 22,
                        ["MeshTransform"] = new JArray(0, 0, 0, 1), ["UVTransform"] = new JArray(1, 1, 0, 0), ["MaxVertexColorIndex"] = -1,
                        ["Material"] = part.Material.Hash.ToString(), ["RenderStage"] = "GenerateGbuffer", ["Group"] = (int)part.GroupIndex
                    });
                }
                terrainOut[terrain.Hash.ToString()] = new JObject
                {
                    ["Identifier"] = tr.Identifier.ToString("X16"), ["Offset"] = new JArray(t.Unk30.X, t.Unk30.Y, t.Unk30.Z, t.Unk30.W),
                    ["Groups"] = groups, ["Parts"] = parts, ["Instances"] = new JArray()
                };
                nTerrainParts += parts.Count;
            }

            // cli74: the baked AO buffer (sent as a vertex buffer) and where each static map data tag's / terrain's segment starts, in entries - as
            // alkahest MapStaticAO::from_tag reads SStaticAmbientOcclusion.ao0
            var mapAO = new JArray();
            foreach (FileHash h in mapAOs)
            {
                try
                {
                    var ao = FileResourcer.Get().GetSchemaTag<SStaticAmbientOcclusion>(h).TagData.AO_1;
                    if (ao is null || ao.Value.Buffer is null) continue;
                    VertexBuffer aoBuf = ao.Value.Buffer; string aoHash = aoBuf.Hash.ToString();
                    _liveBuffers[aoHash + ".vb"] = () => aoBuf.GetReferenceData();
                    var starts = new JObject();
                    foreach (SStaticAmbientOcclusionMappings mp in ao.Value.Mappings) starts[mp.Identifier.ToString("X16")] = mp.Offset;
                    mapAO.Add(new JObject { ["Buffer"] = aoHash, ["Stride"] = (int)aoBuf.TagData.Stride, ["Type"] = (int)aoBuf.TagData.Type, ["Starts"] = starts });
                }
                catch (Exception e) { records.AddOrUpdate("(map AO error) " + e.Message, 1, (_, n) => n + 1); }
            }

            JToken channels;
            try { channels = JToken.Parse(JsonConvert.SerializeObject(GlobalExporter.BuildGlobalChannels(components, null))); }
            catch (Exception e) { channels = new JObject { ["_error"] = e.Message }; }
            var rendering = new JObject();
            foreach (var kv in GlobalExporter.ExportLive())
            {
                string name = kv.Key.EndsWith(".json") ? kv.Key[..^5] : kv.Key;
                try { rendering[name] = JToken.Parse(kv.Value); } catch (Exception) { rendering[name] = kv.Value; }
            }
            Exporter.Get().Reset();
            Out($"TIME {sw.Elapsed.TotalSeconds:F1} live map {bub}: {models.Count} models, {nParts} parts, {nCopies} copies, {sky.Count} sky objects ({nSkyParts} parts, {nSkyCopies} copies), {ents.Count} entities ({nEntParts} parts, {nEntCopies} copies), {terrainOut.Count} terrain ({nTerrainParts} parts), {nMapParts} water/road parts ({nMapCopies} copies), {decoratorsOut.Count} decorators ({nDecModels} models, {nDecInst} instances) ({tRead:F1} s reading)");
            return new JObject
            {
                ["Game"] = Strategy.CurrentStrategy.ToString(), ["Bubble"] = bub, ["Models"] = models, ["SkyObjects"] = sky, ["Entities"] = ents, ["Terrain"] = terrainOut, ["Decorators"] = decoratorsOut, ["MapAO"] = mapAO, ["GlobalChannels"] = channels, ["Rendering"] = rendering,
                ["LightRecords"] = new JArray(lightRecords.OrderBy(l => (string?)l["Tag"]).ThenBy(l => (int?)l["Index"] ?? 0)),
                ["Records"] = JObject.FromObject(records.OrderBy(kv => kv.Key).ToDictionary(kv => kv.Key, kv => kv.Value))
            };
        }
    }

    // cli66: one entity part as the statics' parts (VoxelightRawExporter.Parts' fields) plus what Charm.Renderer's MaterialData reads: Skinned (the
    // material uses the SKINNING scope), GearDye (GEAR_DYE_012), UsesVertexColor (a vertex colour buffer and the VS writes register 5 semantic 8);
    // skipped as RenderObject.CreateMesh does (no material or no vertex shader), and a physics part unless skinned (RenderObject.Bind); a physics
    // part without a colour buffer takes its old-weights buffer there
    static JObject? LiveEntityPart(DynamicMeshPart p, bool physics)
    {
        Material? m = p.Material;
        if (m is null || m.Vertex.Shader is null || p.IndexBuffer is null || p.VertexBuffer0 is null) return null;
        var scopes = m.EnumerateScopes().ToList();
        bool skinned = scopes.Contains(TfxScope.SKINNING);
        if (physics && !skinned) return null;
        var vbc = p.VertexColorBuffer ?? (physics ? p.VertexOldWeightsBuffer : null);
        bool vc = false;
        try { vc = vbc is not null && m.Vertex.Shader.OutputSignatures.Any(x => x.RegisterIndex == 5 && x.SemanticIndex == 8); } catch (Exception) { }
        string Buf(string h, string ext, Func<byte[]> data) { _liveBuffers[h + "." + ext] = data; return h; }
        return JObject.FromObject(new
        {
            Index = p.Index, Group = p.GroupIndex,
            IB = Buf(p.IndexBuffer.Hash.ToString(), "ib", () => p.IndexBuffer.GetReferenceData()), IB32 = p.IndexBuffer.TagData.Is32Bit,
            VB0 = Buf(p.VertexBuffer0.Hash.ToString(), "vb", () => p.VertexBuffer0.GetReferenceData()),
            VB0Stride = (int)p.VertexBuffer0.TagData.Stride, VB0Type = (int)p.VertexBuffer0.TagData.Type,
            VB1 = p.VertexBuffer1 is null ? null : Buf(p.VertexBuffer1.Hash.ToString(), "vb", () => p.VertexBuffer1.GetReferenceData()),
            VB1Stride = p.VertexBuffer1 is null ? 0 : (int)p.VertexBuffer1.TagData.Stride, VB1Type = p.VertexBuffer1 is null ? 0 : (int)p.VertexBuffer1.TagData.Type,
            VBC = vbc is null ? null : Buf(vbc.Hash.ToString(), "vb", () => vbc.GetReferenceData()),
            VBCStride = vbc is null ? 0 : (int)vbc.TagData.Stride, VBCType = vbc is null ? 0 : (int)vbc.TagData.Type,
            IndexOffset = p.IndexOffset, IndexCount = p.IndexCount,
            Topology = p.PrimitiveType == PrimitiveType.Triangles ? "list" : "strip",
            Layout = p.VertexLayoutIndex, MaxVertexColorIndex = p.MaxVertexColorIndex,
            MeshScale = new[] { p.MeshScale.X, p.MeshScale.Y, p.MeshScale.Z, p.MeshScale.W },
            MeshTransform = new[] { p.MeshTransform.X, p.MeshTransform.Y, p.MeshTransform.Z, p.MeshTransform.W },
            UVTransform = new[] { p.UVTransform.X, p.UVTransform.Y, p.UVTransform.Z, p.UVTransform.W },
            Material = m.Hash.ToString(), VertexShader = m.Vertex.Shader.Hash.ToString(), RenderStage = m.RenderStage.ToString(),
            Skinned = skinned, GearDye = scopes.Contains(TfxScope.GEAR_DYE_012), UsesVertexColor = vc, Physics = physics
        });
    }

    // cli65: one SMapSkyObjectsResource's objects, as Charm.Renderer RenderWorld.CreateSkyObjects: skipped when the model is missing, Unk70 is 5
    // or it has a Complex part; the transform decomposed (translation, rotation, scale) as there
    static void LiveSkyObjects(SMapSkyObjectsResource skyResource, ConcurrentBag<(EntityModel, Transform)> into)
    {
        skyResource.SkyObjects?.Load();
        if (skyResource.SkyObjects is null || skyResource.SkyObjects.TagData.Entries is null) return;
        foreach (S80806AA9 element in skyResource.SkyObjects.TagData.Entries)
        {
            if (element.Model.TagData.Model is null || element.Unk70 == 5 || element.Complex is not null) continue;
            Tiger.Schema.Matrix4x4 matrix = element.Transform;
            Vector3 scale = new(); Vector4 trans = new(); Vector4 quat = new();
            matrix.Decompose(out trans, out quat, out scale);
            into.Add((element.Model.TagData.Model, new Transform { Position = trans.ToVec3(), Quaternion = quat, Scale = scale }));
        }
    }

    // cli59: the records the export's entity half (ActivityMapEntityView.ExtractDataTables) puts in the global scene, read the same way.
    // Returns false for a type not handled here.
    static bool LiveGlobalRecord(object? res, SMapDataEntry entry, GlobalExporterScene globalScene, ExporterScene entities, ConcurrentBag<JObject> lightRecords)
    {
        try { LiveLightRecords(res, entry, lightRecords); } catch (Exception e) { lightRecords.Add(new JObject { ["Kind"] = "error", ["Error"] = e.Message }); }
        switch (res)
        {
            case SMapCubemapResource cubemapResource:
                Cubemap cubemap = new(cubemapResource);
                cubemap.CubemapTransform = entry.Transfrom;
                cubemap.LoadIntoExporter();
                return true;
            case SMapLightResource mapLight:
                mapLight.Lights?.Load();
                mapLight.Lights?.LoadIntoExporter();
                return true;
            case SExpensiveLightResource shadowingLight:
                shadowingLight.ShadowingLight?.Load();
                if (shadowingLight.ShadowingLight is not null)
                {
                    shadowingLight.ShadowingLight.Transfrom = entry.Transfrom;
                    shadowingLight.ShadowingLight.LoadIntoExporter();
                }
                return true;
            case SMapDecalsResource decals:
                decals.MapDecals?.Load();
                decals.MapDecals?.LoadIntoExporter(entities);
                return true;
            case SMapAtmosphere atmosphere:
                lock (globalScene) if (!globalScene.Any<SMapAtmosphere>()) globalScene.AddToGlobalScene(atmosphere, true);
                return true;
            case SMapLensFlareResource lensFlare:
                if (lensFlare.LensFlare is not null)
                {
                    lensFlare.LensFlare.Transform = entry.Transfrom;
                    lensFlare.LensFlare.LoadIntoExporter(entities);
                }
                return true;
            case S80806A71 dayCycle:
                lock (globalScene) if (!globalScene.Any<S80806A71>()) globalScene.AddToGlobalScene(dayCycle, true);
                return true;
            default:
                return false;
        }
    }

    // cli60: the lights as the game stores them, for the viewer's deferred light pass (alkahest loaders/map.rs: a light collection's records with
    // their node transforms; a shadowing light's tag with the map entry's transform)
    static void LiveLightRecords(object? res, SMapDataEntry entry, ConcurrentBag<JObject> into)
    {
        static JArray V(Tiger.Schema.Vector4 v) => new JArray(v.X, v.Y, v.Z, v.W);
        switch (res)
        {
            case SMapLightResource mapLight when mapLight.Lights is not null:
            {
                Lights L = mapLight.Lights;
                using TigerReader r = L.GetReader();
                var arr = L.TagData.LightData; var tr = L.TagData.Transforms;
                int size = SchemaDeserializer.Get().GetSchemaStructSize<SMapLightCollection>();
                for (int i = 0; i < arr.Count; i++)
                {
                    SMapLightCollection d = arr.ElementAt(r, i);
                    S80809F4F t = tr.ElementAt(r, i);
                    r.Seek(arr.Offset.AbsoluteOffset + (long)i * size, SeekOrigin.Begin);
                    byte[] raw = r.ReadBytes(size);
                    string? shading = null; try { shading = d.Shading?.Hash.ToString(); } catch (Exception) { }
                    into.Add(new JObject
                    {
                        ["Kind"] = "light", ["Tag"] = L.Hash.ToString(), ["Index"] = i, ["Raw"] = Convert.ToBase64String(raw),
                        ["Rotation"] = V(t.Rotation), ["Translation"] = V(t.Translation), ["Shading"] = shading
                    });
                }
                break;
            }
            case SExpensiveLightResource shadowing when shadowing.ShadowingLight is not null:
            {
                ExpensiveLight L = shadowing.ShadowingLight;
                into.Add(new JObject
                {
                    ["Kind"] = "shadowing", ["Tag"] = L.Hash.ToString(), ["Index"] = 0, ["Raw"] = Convert.ToBase64String(PackageResourcer.Get().GetFileData(L.Hash)),
                    ["Rotation"] = V(entry.Transfrom.Rotation), ["Translation"] = V(entry.Transfrom.Translation),
                    ["Shading"] = L.TagData.Shading is { } sh && sh.IsValid() ? sh.ToString() : null
                });
                break;
            }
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
