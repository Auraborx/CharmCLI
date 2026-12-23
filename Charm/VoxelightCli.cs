// Voxelight command-line mode (CharmCLI fork, GPLv3 like Charm). Runs WITHOUT a window:
//   Charm.exe -voxelight list   -out maps.json              [-charmconfig <config.json>] [-strategy NAME]
//   Charm.exe -voxelight export -activity <hash> -bubble <hash|all> [-out <export folder>] [-charmconfig <config.json>] [-strategy NAME]
//   Charm.exe -voxelight gear-list   [-kinds ship,sparrow] -out gear.json [-icons <folder>]          (cli30: the game's ships / sparrows, D1 and D2)
//   Charm.exe -voxelight gear-export -items <api hash,api hash,...> -out <folder>                    (cli30: one folder per item + voxelight_export.json)
//   Charm.exe -voxelight live -pipe <name> [-connections N]                                         (cli58: the packages served to Voxelight's renderer, VoxelightLive.cs)
//   Charm.exe -voxelight shaders -out <folder> [-limit N]                                            (cli31: every pixel shader of the game, D1 and D2)
// Settings come from Charm's own config.json (the one the Charm window uses, or -charmconfig). For its own run the CLI forces what Voxelight needs
// (shaders saved as HLSL, textures per map folder) in a temporary copy - the user's config.json is never changed by the CLI.
// Each bubble is exported into <export>/Maps/<Destination>/<Bubble>/ with a voxelight_export.json next to its files.
// stdout: "PROGRESS <done>/<total> <step>", "TIME <seconds> <step>", "DONE <folder>"; errors: "ERROR ..." on stderr; exit code 0 = ok.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Tiger;
using Tiger.Exporters;
using Tiger.Schema;
using Tiger.Schema.Activity;
using Tiger.Schema.Investment;

namespace Charm;

public static partial class VoxelightCli
{
    public const string CliVersion = "74";      // cli74: live map: SpeedtreeMeshes (cb10 rows of every tree mesh), parts' Mesh index, MapAO (the statics' / terrain's baked AO), water / road models marked MapRigid, water reflection parts; cli73: undoes cli71's IsInstanceData change (it marked every vertex buffer instanced: flat textures in the viewer, vertex data skipped in exports); cli72: diag only - material reply gains _VertexCB0Diag (Vector4Container validity + real row count vs the 8-row inline fallback) to find why decorator cb0 (CB0[48]) only gets 8 rows      // cli71: input-layout export bugfix - IsInstanceData was hardcoded false (Globals.cs), so instanced buffers (decorators) were read per-vertex and exploded; cli70: decorators sent as RAW instanced data (base models + instance buffer + ranges + S80806C9F placements + speedtree cbuffer), replacing cli68/69 baked copies which the instanced shader could not draw; reply gains "Decorators"; cli69: cli68 fix - decorators/water/road land in scene.Entities (AddMapModelParts DynamicMeshPart overload), now serialized into Models so they actually draw; cli68: live map also routes decorators (SDecoratorMapResource), water (SMapWaterDecal), road decals (SMapRoadDecalsResource) through the static scene (Charm loaders bake instances into map model parts), as the export; cli67: live map also gives Terrain {terrain: {Offset, Groups [TexcoordTransform, Dyemap], Parts (detail level 0, layout 22, strip)}} - as alkahest TerrainPatches reads STerrain; cli66: live map also gives Entities {entity: {Parts (+ Skinned, GearDye, UsesVertexColor, Physics), Instances}} - the map entities with geometry, drawn as Charm.Renderer draws an entity (children offset, physics parts only when skinned); cli65: live map also gives SkyObjects {model: {Parts, Instances}} - the map's sky objects as Charm.Renderer RenderWorld.CreateSkyObjects picks them (Unk70 5 / Complex skipped, transform decomposed); cli64: live "scopes" reply gives each scope's parsed stages (as the export's Scopes.json Parsed) - the viewer runs the decal / transparent scopes; cli63: live op "lookups" - the engine's global lookup textures (RenderGlobals Textures: specular lobe / lobe 3D / tint, iridescence) for Frame 0xA8-0xC0; cli62: cli61's ComputeStage / texture hashes as hex strings (cli61 sent them as objects); cli61: live material reply gives the compute stage (ComputeStage: shader, cbuffer 0, TFX, samplers, textures) and BindMode - Charm.Renderer compute pipelines (uber_depth_default) for the atmosphere; cli60: live map gives LightRecords (each light's raw record + node transform + shading technique, for the viewer's deferred light pass as alkahest), material RenderStatesRaw; cli59: live map also gives Rendering {Atmosphere, LensFlares, Cubemaps, Lights, Decals} (GlobalExporter.ExportLive: the export's own json, nothing written); cli58: live mode (-voxelight live -pipe NAME, VoxelightLive.cs): the packages served over a named pipe to Voxelight's D3D11 renderer while it runs, no export files (Voxelight R243); cli57: Raw/ manifests also give each vertex buffer's type (VB0Type / VB1Type / VBCType: the format the vertex shader reads it as, Voxelight R241); cli56: Raw/ - every model as the game stores it (parts manifest + vertex / index buffers) and Rendering/InputLayouts.json (Voxelight R241: the D3D11 model view); cli55: Cubemaps.json FaceColours - each volume's cubemap averaged per face at mip 8, float (Voxelight R132: the light probes); cli54: each light's techniques (lighting, volumetrics = its fog, light probe) exported to Rendering/LightTechniques and listed in Lights.json Techniques (Voxelight R132); cli53: fog parts (the Volumetrics render stage) exported too, each material json says its RenderStage (Voxelight R132: fog in the model view, never built); cli52: the atmosphere record raw (Atmosphere.json Raw) and Rendering/Unhandled.json - map data Charm skips (Voxelight R132: fog / sky); cli51: Cubemaps.json gives each cubemap volume its raw record words (Raw: the probe-lighting constants, Voxelight R132); cli50: Rendering/Pipelines - the engine's own render pipelines as materials + shader bytecode (Voxelight R132: how the game lights); cli49: the IBL cubemaps also raw (<hash>.raw.dds: HDR as the game stores it, Voxelight R132); cli48: latest (Witch Queen+) static copies' vertex AO in <map>_ao.bin too (Voxelight R230); cli47: Rendering/Scopes (the engine's scope programs, raw + parsed on WQ+: Voxelight R228) and voxelight_ao_probe.json (latest statics' vertex AO: R230); cli46: the list gives each bubble its map data table count (empty bubbles hidden by Voxelight); cli45: ships the Visual C++ runtime (fresh Windows could not export: FbxWrapperNative / DirectXTex); cli44: the S.I.V.A. -> Voxelight rename (-voxelight, voxelight_export.json); cli43: -layout voxelight (<out>\<map>\<bubble> export\); cli42: Shadowkeep bubble names from the map's own string tables (no other map's text)
    public const string CliVersion41Note = "41";      // cli41: Shadowkeep list - destination names as the game writes them, 5-7 digit hashes count as unnamed
    public const string CliVersion40Note = "40";      // cli40: shader bytecode must be DXBC (a stub for a hash the game no longer has is not written)
    public const string CliVersion39Note = "39";      // cli39: + terrain groups' baked AO (info.cfg TerrainAO + <map>_Terrain_ao.bin)
    public const string CliVersion38Note = "38";      // cli38: + decorator copies' decoded per-copy colour (DecoColor)
    public const string CliVersion37Note = "37";      // cli37: + decorator copies' baked AO (one value each, AOStride 4)
    public const string CliVersion36Note = "36";      // cli36: Shadowkeep static copies' baked vertex AO (info.cfg Instances[..].AO + <map>_ao.bin)
    public const string CliVersion35Note = "35";      // cli35: CLI exports write the shaders' bytecode only (no 3Dmigoto HLSL; -hlsl: as before)
                                                // cli34:      // cli34: `bytecode -export <map export>` writes the missing PS_ / VS_<hash>.dxbc of an older export; exports write VS_<hash>.dxbc too
                                                // cli33: the decompiler's cache (hlsl_temp) checks the bytecode, not only the hash; `shaders` rewrites a stale .hlsl
                                                // cli32: map exports and `shaders` also write PS_<hash>.dxbc (the compiled bytecode) next to the .hlsl
                                                // cli31: shaders - every pixel shader of the game (Voxelight map 2 step 6: the C++ core's coverage)
    public const string CliVersion30Note = "30";      // cli30: gear-list / gear-export (ships and sparrows straight from the game)
    public const string CliVersion29Note = "29";      // cli16: D1 activity layers (patrol / strike / raid / mission bubble sets) in list
    public const string CliVersion14Note = "14";      // cli14: D1 doorways (links) from the activity's name table

    public static bool Wanted(string[] args) => args.Any(a => string.Equals(a, "-voxelight", StringComparison.OrdinalIgnoreCase));

    static string? Arg(string[] args, string name)
    {
        for (int i = 0; i < args.Length - 1; i++)
            if (string.Equals(args[i], "-" + name, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
        return null;
    }

    static void Out(string s) { Console.Out.WriteLine(s); Console.Out.Flush(); }
    static void Err(string s) { Console.Error.WriteLine("ERROR " + s); Console.Error.Flush(); }

    public static int Run(string[] args)
    {
        try
        {
            string cmd = Arg(args, "voxelight") ?? "";
            Stopwatch sw = Stopwatch.StartNew();
            if (!Init(args)) return 1;
            Out($"TIME {sw.Elapsed.TotalSeconds:F1} start-up (game version {Strategy.CurrentStrategy})");
            foreach (string l in VoxelightTimes.TakeLines()) Out("  " + l);
            switch (cmd.ToLowerInvariant())
            {
                case "list": return List(args);
                case "export": return Export(args);
                case "serve": return Serve(args);
                case "live": return Live(args);           // cli58 (Voxelight R243): the packages served to the renderer while it runs
                default: Err($"unknown command '{cmd}' (list, export, serve, live)"); return 1;
            }
        }
        catch (Exception e)
        {
            Err(e.ToString());
            return 1;
        }
    }

    // ---- start-up: Charm's settings (a temporary copy with Voxelight's must-haves), the game-version singletons, the subsystems --------------------
    static bool Init(string[] args)
    {
        string baseDir = AppDomain.CurrentDomain.BaseDirectory;
        string cfgPath = Arg(args, "charmconfig") ?? Path.Combine(baseDir, "config.json");
        if (!File.Exists(cfgPath)) { Err($"Charm settings not found: {cfgPath} (set the game version, packages folder and export folder first)"); return false; }
        JObject cfg = JObject.Parse(File.ReadAllText(cfgPath));
        JObject common = (JObject?)cfg["Common"] ?? new JObject();
        common["SaveShaderHLSL"] = true;                    // Voxelight reads Shaders/HLSL
        common["SingleFolderMapAssetsEnabled"] = false;     // textures in each map folder
        string? tex = Arg(args, "textures");                // png (default for Voxelight) / tga / dds
        if (tex != null)
            common["OutputTextureFormat"] = tex.ToLowerInvariant() switch { "tga" => "TGA", "dds" => "DDS_BGRA_BC3_DX10", _ => "PNG" };
        cfg["Common"] = common;
        string tmp = Path.Combine(Path.GetTempPath(), $"charmcli_config_{Environment.ProcessId}.json");
        File.WriteAllText(tmp, cfg.ToString(Formatting.Indented));

        List<string> a2 = args.ToList();
        int ci = a2.FindIndex(x => string.Equals(x, "-config", StringComparison.OrdinalIgnoreCase));
        if (ci >= 0 && ci + 1 < a2.Count) a2.RemoveRange(ci, 2);
        a2.Add("-config"); a2.Add(tmp);
        TigerInstance.Args = new TigerArgs(a2.ToArray());

        // -oodle <folder>: load Oodle (oo2core_*_win64.dll, needed to read the game's packages) from that folder instead of ThirdParty\ -
        // Voxelight never ships Oodle; it points CharmCLI at the copy that comes with the game (bin\x64) or with the user's own Charm.
        string? oodle = Arg(args, "oodle");
        if (!string.IsNullOrEmpty(oodle))
        {
            if (!Directory.Exists(oodle)) { Err($"Oodle folder not found: {oodle}"); return false; }
            System.Runtime.InteropServices.NativeLibrary.SetDllImportResolver(typeof(FileHash).Assembly, (name, asm, path) =>
            {
                if (name.IndexOf("oo2core", StringComparison.OrdinalIgnoreCase) < 0) return IntPtr.Zero;
                string f = Path.Combine(oodle, Path.GetFileName(name));
                if (!f.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) f += ".dll";
                return File.Exists(f) ? System.Runtime.InteropServices.NativeLibrary.Load(f) : IntPtr.Zero;
            });
        }
        var swi = Stopwatch.StartNew();
        MainWindow.InitialiseStrategistSingletons();
        VoxelightTimes.Add("start-up: game-version singletons (find + register)", swi); swi.Restart();
        TigerInstance.InitialiseSubsystems();
        VoxelightTimes.Add("start-up: subsystems (settings, packages, strings)", swi);
        ConfigSubsystem config = TigerInstance.GetSubsystem<ConfigSubsystem>();
        TextureExporter.SetTextureFormat(config.GetOutputTextureFormat());
        ApplyOptions(args);
        if (Strategy.CurrentStrategy == TigerStrategy.NONE) { Err("no game version chosen in Charm's settings"); return false; }
        if (config.GetPackagesPath(Strategy.CurrentStrategy) == "") { Err($"no packages folder set for {Strategy.CurrentStrategy}"); return false; }
        return true;
    }

    // the per-run switches (also per command in -voxelight serve: each command starts from the defaults)
    static void ApplyOptions(string[] args)
    {
        VoxelightParallel.Threads = Math.Max(1, Environment.ProcessorCount); VoxelightParallel.FbxThreads = 1; VoxelightParallel.FbxRecycle = 500; VoxelightParallel.OwnFbxWriter = true;
        VoxelightParallel.MaxTex = 0; VoxelightParallel.RawDds = false;
        // -threads N: cores for saving textures (default: all; 1 = Charm's original one-by-one order). -texlock: keep Charm's global encoder lock.
        if (int.TryParse(Arg(args, "threads"), out int th) && th > 0) VoxelightParallel.Threads = th;
        VoxelightParallel.Enabled = VoxelightParallel.Threads > 1;
        if (int.TryParse(Arg(args, "fbxthreads"), out int fth) && fth > 0) VoxelightParallel.FbxThreads = fth;
        if (int.TryParse(Arg(args, "fbxrecycle"), out int frc) && frc >= 0) VoxelightParallel.FbxRecycle = frc;
        if (string.Equals(Arg(args, "fbxwriter"), "sdk", StringComparison.OrdinalIgnoreCase)) VoxelightParallel.OwnFbxWriter = false;
        // -png fast: CharmCLI's own PNG writer. Measured 2026-11-08 (Io): no faster than Charm's WIC encoder (75 vs 78 s summed, same file sizes) -> off by default
        VoxelightParallel.FastPng = string.Equals(Arg(args, "png"), "fast", StringComparison.OrdinalIgnoreCase);
        if (int.TryParse(Arg(args, "maxtex"), out int mt) && mt >= 0) VoxelightParallel.MaxTex = mt;
        VoxelightParallel.RawDds = string.Equals(Arg(args, "texfile"), "dds", StringComparison.OrdinalIgnoreCase);   // Voxelight 2.17+ passes -texfile dds
        VoxelightParallel.SkipUnusedTextures = !args.Any(a => string.Equals(a, "-alltextures", StringComparison.OrdinalIgnoreCase));
        VoxelightParallel.NoTextureLock = !args.Any(a => string.Equals(a, "-texlock", StringComparison.OrdinalIgnoreCase));
        VoxelightParallel.DumpD1Shaders = VoxelightParallel.DumpD1ShadersEnv || args.Any(a => string.Equals(a, "-d1shaders", StringComparison.OrdinalIgnoreCase));   // D1 only: raw PS4 shader files to Shaders/PS4/
        VoxelightParallel.BytecodeOnly = !args.Any(a => string.Equals(a, "-hlsl", StringComparison.OrdinalIgnoreCase));       // cli35: no HLSL decompile (-hlsl: decompile)
    }

    // ---- -voxelight serve (Voxelight 2.17+): start once, then run one command per line on stdin (a JSON array: ["export", "-activity", "...", ...]),
    // each answered with its usual lines and "END <exit code>".  The game data stays loaded between commands (start-up ~3-5 s saved each time).
    // stdin closed or "quit" -> exit.
    static int Serve(string[] startArgs)
    {
        Out("READY " + CliVersion);
        string? line;
        while ((line = Console.In.ReadLine()) != null)
        {
            line = line.Trim();
            if (line.Length == 0) continue;
            if (line == "quit") break;
            int rc;
            try
            {
                string[] a = JArray.Parse(line).Select(t => t.ToString()).ToArray();
                string c = a.Length > 0 ? a[0].ToLowerInvariant() : "";
                string[] full = new[] { "-voxelight", c }.Concat(a.Skip(1)).ToArray();
                ApplyOptions(full);
                rc = c switch { "list" => List(full), "export" => Export(full),
                               _ => Fail($"unknown command '{c}' (list, export)") };
            }
            catch (Exception e) { Err(e.ToString()); rc = 1; }
            foreach (string l in VoxelightTimes.TakeLines()) Out("  " + l);
            Out($"END {rc}");
        }
        return 0;
    }
    static int Fail(string m) { Err(m); return 1; }

    // ---- names: Charm's window loads every activity's own string table when its activity list opens; bubble names such as "Aurora Reach" live there
    // and not in the global strings, so without this the CLI printed their hash (D8E3AE56) instead of the name.
    static bool _activityStrings;
    static void LoadActivityStrings()
    {
        if (_activityStrings) return;
        _activityStrings = true;
        Stopwatch sw = Stopwatch.StartNew();
        GlobalStrings gs = GlobalStrings.Get();
        try
        {
            switch (Strategy.CurrentStrategy)
            {
                case TigerStrategy.DESTINY1_RISE_OF_IRON:
                    System.Threading.Tasks.Parallel.ForEach(PackageResourcer.Get().GetD1Activities(), a =>
                    {
                        if (a.Value != 0x80800616) return;
                        try { gs.AddStrings(FileResourcer.Get().GetSchemaTag<Tiger.Schema.Activity.DESTINY1_RISE_OF_IRON.SUnkActivity_ROI>(a.Key).TagData.LocalizedStrings); } catch { }
                    });
                    break;
                case TigerStrategy.DESTINY2_SHADOWKEEP_2601 or TigerStrategy.DESTINY2_SHADOWKEEP_2999:
                    System.Threading.Tasks.Parallel.ForEach(PackageResourcer.Get().GetAllHashes<Tiger.Schema.Activity.DESTINY2_SHADOWKEEP_2601.SUnkActivity_SK>(), h =>
                    {
                        try { gs.AddStrings(FileResourcer.Get().GetSchemaTag<Tiger.Schema.Activity.DESTINY2_SHADOWKEEP_2601.SUnkActivity_SK>(h).TagData.LocalizedStrings); } catch { }
                    });
                    break;
                default:
                    System.Threading.Tasks.Parallel.ForEach(PackageResourcer.Get().GetAllHashes<Tiger.Schema.Activity.DESTINY2_BEYONDLIGHT_3402.S80808E8B>(), h =>
                    {
                        try { gs.AddStrings(FileResourcer.Get().GetSchemaTag<Tiger.Schema.Activity.DESTINY2_BEYONDLIGHT_3402.S80808E8B>(h).TagData.StringContainer); } catch { }
                    });
                    break;
            }
        }
        catch (Exception e) { Out($"SKIP activity strings: {e.Message}"); }
        Out($"TIME {sw.Elapsed.TotalSeconds:F1} activity strings");
    }

    // cli12: the game's activities.  Destiny 1 keeps them in its own named-tag table (class 8080052E), as Charm's window reads them
    // (ActivityListView.PopulateD1Activities); GetAllHashes<IActivity> finds none there, so the D1 map list was empty.
    static List<FileHash> ActivityHashes()
    {
        // cli29: sorted by hash - the game's tables come back in another order each run (user, 2026-11-16: the list must be in a fixed order)
        if (Strategy.CurrentStrategy == TigerStrategy.DESTINY1_RISE_OF_IRON)
            return PackageResourcer.Get().GetD1Activities().Where(kv => kv.Value == 0x8080052E).Select(kv => kv.Key).OrderBy(h => h.Hash32).ToList();
        return PackageResourcer.Get().GetAllHashes<IActivity>().OrderBy(h => h.Hash32).ToList();
    }

    // cli13: labels for things the game leaves unnamed (mostly Destiny 1). A bubble whose name string is missing (Charm shows its hash or nothing)
    // gets the dev name of its map tag when the game has one; a destination that is only the activity hash gets the activity's dev name.
    // cli41 (2026-11-25, user: Shadowkeep list): a hash printed without its leading zeros ('1B51660') is a hash too - 5..8 hex digits with a digit in them
    static bool IsHashLike(string s) => string.IsNullOrWhiteSpace(s) || (System.Text.RegularExpressions.Regex.IsMatch(s.Trim(), "^[0-9A-Fa-f]{5,8}$") && s.Any(char.IsDigit));
    static string BubbleLabel(Bubble b)
    {
        string n = (b.Name ?? "").Trim();
        if (!IsHashLike(n) || b.ChildMapReference is null) return n;
        string dev = PackageResourcer.Get().GetActivityName(b.ChildMapReference.Hash);
        if (!string.IsNullOrWhiteSpace(dev) && dev != "Activity name not found.") return dev.Trim();
        return n == "" ? b.ChildMapReference.Hash.ToString() : n;
    }
    // cli41 (2026-11-25, user: Shadowkeep list showed 'The Last City_ Earth', 'Kell_s Grave'): Charm's Activity.DestinationName is made safe for file
    // names (':' and '\'' -> '_').  The list wants the game's own text: Shadowkeep's destination strings by activity dev name (as Charm's activity list
    // reads them), else a bubble name whose file-safe form is the destination (Charm uses the only bubble's name for one-bubble maps).
    static Dictionary<string, string>? _skDest;
    static string? SkDestination(FileHash h)
    {
        if (Strategy.CurrentStrategy is not (TigerStrategy.DESTINY2_SHADOWKEEP_2601 or TigerStrategy.DESTINY2_SHADOWKEEP_2999)) return null;
        lock (typeof(VoxelightCli))
        {
            if (_skDest is null)
            {
                var d = new Dictionary<string, string>();
                foreach (var th in PackageResourcer.Get().GetAllHashes<Tiger.Schema.Activity.DESTINY2_SHADOWKEEP_2601.SUnkActivity_SK>())
                    try
                    {
                        var t = FileResourcer.Get().GetSchemaTag<Tiger.Schema.Activity.DESTINY2_SHADOWKEEP_2601.SUnkActivity_SK>(th).TagData;
                        string nm = GlobalStrings.Get().GetString(t.DestinationName), dev = t.ActivityDevName.Value;
                        if (!string.IsNullOrWhiteSpace(dev) && !IsHashLike(nm) && !d.ContainsKey(dev)) d[dev] = nm.Trim();
                    }
                    catch { }
                _skDest = d;
            }
        }
        string[] p = PackageResourcer.Get().GetActivityName(h).Split(':');
        return p.Length > 1 && _skDest.TryGetValue(p[1], out string? n) ? n : null;
    }
    static string Unsanitized(string d, IActivity act, FileHash h)
    {
        try { foreach (Bubble b in Bubbles(act, h)) { string bn = (b.Name ?? "").Trim(); if (bn.Length > 0 && bn != d && Helpers.SanitizeString(bn) == d) return bn; } } catch { }
        return d;
    }
    static string DestinationLabel(IActivity act, FileHash h)
    {
        string d = D1Destination(act, h) ?? SkDestination(h) ?? Unsanitized(act.DestinationName ?? "", act, h);
        if (!IsHashLike(d)) return d;
        string[] p = PackageResourcer.Get().GetActivityName(h).Split(':');
        return p.Length > 1 && p[1].Length > 0 ? p[1] : d;
    }

    // cli16: Destiny 1 activity layers. A D1 map root (e.g. map:venus, all 29 bubbles) is shared by its patrol, strikes, raid and missions; each
    // activity's scenario (named tag '<name>:scenario_client', class 80800616, same dev name as the map) has one S808008F0 per bubble:
    // +0x18 = the bubble's index in the map's bubble list, +0x1C = that bubble's script. The bubbles the activity does not use all share one
    // 'empty' script (the most common one) - so used = the bubbles with a script of their own. Checked on Venus against the strike / raid routes.
    // cli19: which bubbles connect (Destiny 1), cheaply: the connection rows of the map's name table, each listed by exactly two bubbles -> [[i, j], ...]
    // (bubble indices in the map's bubble list; the same rows LinksD1 reads, without opening the doorway rooms)
    static List<int[]>? D1LinkPairs(IActivity act)
    {
        if (act is not Tiger.Schema.Activity.DESTINY1_RISE_OF_IRON.Activity d1) return null;
        var res = new List<int[]>();
        try
        {
            var t = d1.TagData; if (t.LocationNames is null) return res;
            var ln = t.LocationNames.TagData;
            var byName = new Dictionary<uint, int>();
            foreach (var r in ln.BubbleNames) if (r.BubbleIndex >= 0) byName[r.BubbleName.Hash32] = r.BubbleIndex;
            var users = new Dictionary<int, List<int>>();
            foreach (var u in ln.Unk30)
            {
                if (!byName.TryGetValue(u.BubbleName.Hash32, out int bi)) continue;
                foreach (var c in u.Unk08) { if (!users.TryGetValue(c.Unk00, out var l)) users[c.Unk00] = l = new List<int>(); if (!l.Contains(bi)) l.Add(bi); }
            }
            foreach (var l in users.Values) if (l.Count == 2) res.Add(new[] { l[0], l[1] });
        }
        catch { }
        return res;
    }

    // cli21: where you appear in a Destiny 1 activity. The scripts place entities of fixed types (u32 at the entity tag +0x50): 83A68F72 = a player
    // spawn / respawn point (the patrol's Headlands spawn on Venus), 291F9107 = an activity's start point (the strike icons on the map: The Cinders,
    // N/GEN Branch). Placed in one bubble's table -> that bubble's index; placed in (almost) every table -> -1 (activity-wide).
    static readonly Dictionary<uint, uint> _entType = new();
    static uint EntType(FileHash e)
    {
        lock (_entType)
            if (_entType.TryGetValue(e.Hash32, out uint t0)) return t0;
        uint t = 0;
        try { byte[] d = PackageResourcer.Get().GetFileData(e); if (d.Length >= 0x54) t = BitConverter.ToUInt32(d, 0x50); } catch { }
        lock (_entType) _entType[e.Hash32] = t;
        return t;
    }
    static List<object> D1Spawns(Tag<Tiger.Schema.Activity.DESTINY1_RISE_OF_IRON.SUnkActivity_ROI> ua, int nBubbles)
    {
        var seen = new Dictionary<string, (string type, float[] pos, float[] rot, string ent, HashSet<int> where)>();
        int ntab = 0;
        foreach (var loc in ua.TagData.Unk48)
            foreach (var e2 in loc.Unk08)
            {
                int bi = -1;
                try { byte[] d8 = PackageResourcer.Get().GetFileData(e2.Unk34.Hash); bi = BitConverter.ToInt32(d8, 0x18); } catch { }
                ntab++;
                try
                {
                    var t8 = FileResourcer.Get().GetSchemaTag<Tiger.Schema.Activity.DESTINY1_RISE_OF_IRON.S808008F0>(e2.Unk34.Hash);
                    var ch = FileResourcer.Get().GetSchemaTag<Tiger.Schema.Activity.DESTINY1_RISE_OF_IRON.SF0088080_Child>(t8.TagData.Unk1C);
                    var all = new List<Tiger.Schema.Activity.DESTINY1_RISE_OF_IRON.S808040D3>();
                    try { all.AddRange(ch.TagData.Unk08); } catch { }
                    try { all.AddRange(ch.TagData.Unk18); } catch { }
                    try { all.AddRange(ch.TagData.Unk28); } catch { }
                    foreach (var r0 in all)
                        try
                        {
                            var u0 = FileResourcer.Get().GetSchemaTag<Tiger.Schema.Activity.DESTINY1_RISE_OF_IRON.S8080076E>(r0.Unk00);
                            foreach (var a5 in u0.TagData.Unk30)
                            {
                                if (a5.Unk10 is null) continue;
                                foreach (var e in a5.Unk10.TagData.DataEntries)
                                {
                                    if (e.Entity is null) continue;
                                    uint ty = EntType(e.Entity.Hash);
                                    string tn = ty == 0x83A68F72 ? "spawn" : ty == 0x291F9107 ? "start" : "";
                                    if (tn == "") continue;
                                    var p = e.Transfrom.Translation; var q = e.Transfrom.Rotation;
                                    string k = e.Entity.Hash.ToString() + "|" + p.X.ToString("F2") + "|" + p.Y.ToString("F2") + "|" + p.Z.ToString("F2");
                                    if (!seen.TryGetValue(k, out var v)) seen[k] = v = (tn, new[] { p.X, p.Y, p.Z }, new[] { q.X, q.Y, q.Z, q.W }, e.Entity.Hash.ToString(), new HashSet<int>());
                                    v.where.Add(bi);
                                }
                            }
                        }
                        catch { }
                }
                catch { }
            }
        return seen.Values.Select(v => (object)new { type = v.type, entity = v.ent, pos = v.pos, rot = v.rot,
                                                     bubble = v.where.Count == 1 ? v.where.First() : -1, tables = v.where.Count }).ToList();
    }

    static Dictionary<string, List<FileHash>>? _d1Scenarios;
    static Dictionary<string, List<uint>>? _d1ScStrings;           // cli29: dev name -> its scenarios' string containers (in scenario hash order)
    static readonly object _d1ScLock = new();                       // cli28: list reads activities on several threads - the table is made once
    static Dictionary<string, List<FileHash>> D1Scenarios()
    {
        lock (_d1ScLock)
            if (_d1Scenarios is null)
            {
                // cli29: in scenario hash order (the game's table comes in another order each run: the layers changed order)
                var sc = new Dictionary<string, List<FileHash>>(); var ss = new Dictionary<string, List<uint>>();
                foreach (var kv in PackageResourcer.Get().GetD1Activities().Where(kv => kv.Value == 0x80800616).OrderBy(kv => kv.Key.Hash32))
                    try
                    {
                        var ua = FileResourcer.Get().GetSchemaTag<Tiger.Schema.Activity.DESTINY1_RISE_OF_IRON.SUnkActivity_ROI>(kv.Key);
                        string dv = ua.TagData.ActivityDevName?.Value ?? "";
                        if (!sc.ContainsKey(dv)) { sc[dv] = new(); ss[dv] = new(); }
                        sc[dv].Add(kv.Key);
                        var ls = ua.TagData.LocalizedStrings;
                        if (ls is not null && !ss[dv].Contains(ls.Hash.Hash32)) ss[dv].Add(ls.Hash.Hash32);
                    }
                    catch { }
                _d1ScStrings = ss; _d1Scenarios = sc;
            }
        return _d1Scenarios!;
    }
    static string D1Dev(FileHash root) => (PackageResourcer.Get().GetActivityName(root) ?? "").Split(':').ElementAtOrDefault(1) ?? "";
    static IReadOnlyList<uint> D1Strings(FileHash root) { D1Scenarios(); return _d1ScStrings!.TryGetValue(D1Dev(root), out var l) ? l : new List<uint>(); }

    // cli29 (user, 2026-11-16: 'names should not be changing'): two string containers can hold different text under one string hash (bubble
    // 80C99252: 'Ishtar Commons' and 'Tower Plaza'); which one Charm returned changed between runs.  A D1 map's names now come from the string
    // containers of its own scenarios first (the activities that play on it), then from the lowest container hash (GlobalStrings).
    // cli42 (2026-11-25, user: 'Scarlet Keep is on the Moon, not the Tangled Shore'): Shadowkeep has the same problem as D1 - every activity's
    // string table goes into one pool, and tables of different maps hold different text under one string hash.  A Shadowkeep map's bubble names
    // now come from the string tables of its own activities (SUnkActivity_SK with its dev name) first, then from tables that belong to no other
    // map; text that only another map's table has is not used (the bubble shows its hash instead).
    static Dictionary<string, List<uint>>? _skStrings; static HashSet<uint>? _skAllStrings;
    static readonly object _skLock = new();
    static void SkTables()
    {
        lock (_skLock)
            if (_skStrings is null)
            {
                var ss = new Dictionary<string, List<uint>>(); var all = new HashSet<uint>();
                foreach (var th in PackageResourcer.Get().GetAllHashes<Tiger.Schema.Activity.DESTINY2_SHADOWKEEP_2601.SUnkActivity_SK>().OrderBy(x => x.Hash32))
                    try
                    {
                        var t = FileResourcer.Get().GetSchemaTag<Tiger.Schema.Activity.DESTINY2_SHADOWKEEP_2601.SUnkActivity_SK>(th).TagData;
                        string dv = t.ActivityDevName?.Value ?? ""; var ls = t.LocalizedStrings;
                        if (ls is null) continue;
                        if (!ss.ContainsKey(dv)) ss[dv] = new();
                        if (!ss[dv].Contains(ls.Hash.Hash32)) ss[dv].Add(ls.Hash.Hash32);
                        all.Add(ls.Hash.Hash32);
                    }
                    catch { }
                _skStrings = ss; _skAllStrings = all;
            }
    }
    static List<Bubble> Bubbles(IActivity act, FileHash root)
    {
        if (act is Tiger.Schema.Activity.DESTINY2_SHADOWKEEP_2601.Activity sk && Environment.GetEnvironmentVariable("VOXELIGHT_SK_OWN_NAMES") != "0")
        {
            SkTables();
            var own = _skStrings!.TryGetValue(D1Dev(root), out var l0) ? l0 : new List<uint>();
            var avoid = own.Count > 0 ? new HashSet<uint>(_skAllStrings!) : new HashSet<uint>(); foreach (uint c in own) avoid.Remove(c);      // (a map with no tables of its own: as before)
            var res0 = new List<Bubble>(); var t0 = sk.TagData;
            for (int i = 0; i < t0.Bubbles.Count; i++)
            {
                var b = t0.Bubbles[i];
                if (b.MapReference is null || b.MapReference.TagData.ChildMapReference == null) continue;
                string name = "";
                try { name = GlobalStrings.Get().GetStringOwn(t0.LocationNames.TagData.BubbleNames.First(e => e.BubbleIndex == i).BubbleName, own, avoid); }
                catch { }
                res0.Add(new Bubble { Name = name, ChildMapReference = b.MapReference.TagData.ChildMapReference });
            }
            return res0;
        }
        if (act is not Tiger.Schema.Activity.DESTINY1_RISE_OF_IRON.Activity d1) return act.EnumerateBubbles().ToList();
        var res = new List<Bubble>(); var pref = D1Strings(root); var t = d1.TagData;
        for (int i = 0; i < t.Bubbles.Count; i++)
        {
            var b = t.Bubbles[i];
            if (b.ChildMapReference is null) continue;
            string name = "";
            try
            {
                var row = t.LocationNames.TagData.BubbleNames.First(e => e.BubbleIndex == i);
                name = GlobalStrings.Get().GetStringPreferring(row.BubbleName, pref);
            }
            catch { }
            res.Add(new Bubble { Name = name, ChildMapReference = b.ChildMapReference });
        }
        return res;
    }
    // (as Activity.GetDestinationName for D1, with the scenarios in hash order and the map's own strings first)
    static string? D1Destination(IActivity act, FileHash root)
    {
        if (act is not Tiger.Schema.Activity.DESTINY1_RISE_OF_IRON.Activity) return null;
        try
        {
            string dev = D1Dev(root);
            if (!D1Scenarios().TryGetValue(dev, out var scen) || scen.Count == 0) return root.ToString();
            var ua = FileResourcer.Get().GetSchemaTag<Tiger.Schema.Activity.DESTINY1_RISE_OF_IRON.SUnkActivity_ROI>(scen[0]);
            string d;
            if (!GlobalStrings.Get().CheckString(ua.TagData.DestinationName))
            {
                var bl = Bubbles(act, root); d = bl.Count == 1 ? bl[0].Name : dev;
            }
            else d = GlobalStrings.Get().GetStringPreferring(ua.TagData.DestinationName, D1Strings(root));
            return Helpers.SanitizeString(d ?? "");
        }
        catch { return null; }
    }
    static List<object>? D1Layers(FileHash root, IActivity act)
    {
        if (Strategy.CurrentStrategy != TigerStrategy.DESTINY1_RISE_OF_IRON) return null;
        var res = new List<object>();
        try
        {
            string dev = D1Dev(root);
            if (!D1Scenarios().TryGetValue(dev, out var scen)) return res;
            var bl = Bubbles(act, root);
            foreach (FileHash sh in scen)
            {
                try
                {
                    var ua = FileResourcer.Get().GetSchemaTag<Tiger.Schema.Activity.DESTINY1_RISE_OF_IRON.SUnkActivity_ROI>(sh);
                    var per = new List<(int i, uint t)>();
                    foreach (var loc in ua.TagData.Unk48)
                        foreach (var e2 in loc.Unk08)
                            try { byte[] d = PackageResourcer.Get().GetFileData(e2.Unk34.Hash); per.Add((BitConverter.ToInt32(d, 0x18), BitConverter.ToUInt32(d, 0x1C))); } catch { }
                    if (per.Count == 0) continue;
                    uint empty = per.GroupBy(x => x.t).OrderByDescending(g => g.Count()).First().Key;
                    var used = per.Where(x => x.t != empty && x.i >= 0 && x.i < bl.Count).Select(x => x.i).Distinct().OrderBy(i => i).ToList();
                    string nm = (PackageResourcer.Get().GetActivityName(sh) ?? "").Split(':')[0];
                    var spawns = D1Spawns(ua, bl.Count);
                    string kind = nm.StartsWith("patrol") ? "patrol" : nm.Contains("raid") ? "raid" : (nm.StartsWith("strike") || nm.Contains("_portal_")) ? "strike"
                                : nm.StartsWith("act_") ? "story" : nm.StartsWith("mission") ? "mission" : nm.StartsWith("quest") ? "quest"
                                : nm.StartsWith("pvp") ? "pvp" : "other";
                    res.Add(new
                    {
                        name = nm, scenario = sh.ToString(), kind, spawns,
                        bubbles = used.Select(i => new { name = BubbleLabel(bl[i]), hash = bl[i].ChildMapReference?.Hash.ToString() }).ToList()
                    });
                }
                catch (Exception e) { res.Add(new { name = sh.ToString(), error = e.Message }); }
            }
        }
        catch (Exception e) { res.Add(new { error = e.Message }); }
        return res;
    }

    // cli46 (Voxelight 2026-12-07, user: "bubbles with nothing in them don't have to appear in the list"): how many map data tables a bubble's
    // maps hold (what an export reads: statics, terrain, entities, decorators ...).  0 = an export would come out empty; -1 = could not be read.
    static int TableCount(Bubble b)
    {
        try
        {
            if (b.ChildMapReference is null) return -1;
            Tag<SBubbleDefinition> def = FileResourcer.Get().GetSchemaTag<SBubbleDefinition>(b.ChildMapReference.Hash);
            int n = 0;
            foreach (var m in def.TagData.MapResources)
                if (m.MapContainer is not null) n += m.MapContainer.TagData.MapDataTables.Count(dt => dt.MapDataTable is not null);
            return n;
        }
        catch { return -1; }
    }

    // ---- list: every activity with its destination and bubbles -----------------------------------------------------------------------------------
    static int List(string[] args)
    {
        string outPath = Arg(args, "out") ?? "maps.json";
        Stopwatch sw = Stopwatch.StartNew();
        LoadActivityStrings();
        var hashes = ActivityHashes();
        // cli28 (Voxelight 2026-11-16, user: 'speed up reading the map list'): the activities are read side by side, one per thread, and written in the
        // same order as before.  -listthreads 1 reads them one by one (the old way; voxelight_tools\36_build_and_test_list_threads.bat compares the two files)
        int nth = Math.Max(1, Environment.ProcessorCount);
        if (int.TryParse(Arg(args, "listthreads"), out int lt) && lt > 0) nth = lt;
        var slots = new object?[hashes.Count]; int n = 0;
        System.Threading.Tasks.Parallel.For(0, hashes.Count, new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = nth }, i =>
        {
            FileHash h = hashes[i];
            try
            {
                string name = PackageResourcer.Get().GetActivityName(h);
                IActivity act = FileResourcer.Get().GetFileInterface<IActivity>(h);
                var bubbles = new List<object>();
                foreach (Bubble b in Bubbles(act, h))
                    if (b.ChildMapReference is not null) bubbles.Add(new { name = BubbleLabel(b), hash = b.ChildMapReference.Hash.ToString(), tables = TableCount(b) });   // cli13: trimmed (D1 names end in spaces), unnamed ones labelled; cli46: + its map data tables
                slots[i] = new { hash = h.ToString(), name, destination = DestinationLabel(act, h), bubbles, layers = D1Layers(h, act), links = D1LinkPairs(act) };
            }
            catch (Exception e) { Out($"SKIP {h}: {e.Message}"); }
            int d = System.Threading.Interlocked.Increment(ref n);
            if (d % 10 == 0 || d == hashes.Count) Out($"PROGRESS {d}/{hashes.Count} reading activities");
        });
        var rows = slots.Where(r => r is not null).ToList();
        File.WriteAllText(outPath, JsonConvert.SerializeObject(new
        {
            cli = CliVersion, charm = CharmApp.CurrentVersion.Id, game = Strategy.CurrentStrategy.ToString(), activities = rows
        }, Formatting.Indented));
        Out($"TIME {sw.Elapsed.TotalSeconds:F1} list ({rows.Count} activities)");
        Out($"DONE {Path.GetFullPath(outPath)}");
        return 0;
    }

    // ---- export: one folder per bubble (statics + terrain, then the map resources: entities, sky, decorators, decals, lights ...) -----------------
    static int Export(string[] args)
    {
        string? actArg = Arg(args, "activity"), bubArg = Arg(args, "bubble");
        if (actArg == null) { Err("-activity <hash> is needed"); return 1; }
        // the hash as the list printed it (Hash32 in hex).  NOT new FileHash(string): that swaps the bytes of any text ending in 80 / 81
        // (it takes it for a file-name style hash) - map:tangled_shore 80FCF281 became 81F2FC80 ('package id not in the package paths cache').
        if (!uint.TryParse(actArg, System.Globalization.NumberStyles.HexNumber, null, out uint actHash)) { Err($"bad -activity hash: {actArg}"); return 1; }
        LoadActivityStrings();
        IActivity act = FileResourcer.Get().GetFileInterface<IActivity>(new FileHash(actHash));
        string root = Arg(args, "out") ?? TigerInstance.GetSubsystem<ConfigSubsystem>().GetExportSavePath();
        string dest = Helpers.SanitizeString(DestinationLabel(act, act.FileHash) is { Length: > 0 } dl ? dl : "Map");
        var bubbles = Bubbles(act, act.FileHash).Where(b => b.ChildMapReference is not null)      // cli29: the names the list gives (folder names)
            .Where(b => bubArg == null || bubArg.Equals("all", StringComparison.OrdinalIgnoreCase) || b.ChildMapReference.Hash.ToString().Equals(bubArg, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (bubbles.Count == 0) { Err("no such bubble in this activity"); return 1; }
        int step = 0, total = bubbles.Count * 2;
        foreach (Bubble b in bubbles)
        {
            string bname = Helpers.SanitizeString(BubbleLabel(b));   // cli13: same label as the list (no folder ending in a space: Windows drops it)
            // cli43 (Voxelight R100): -layout voxelight -> <out>\<map>\<bubble> export\ (Voxelight passes -out <main folder>\<game version>; its
            // builds go next to it in <map>\<bubble>\).  Without it, as before: <out>\Maps\<map>\<bubble>\
            string savePath = (Arg(args, "layout") ?? "").Equals("voxelight", StringComparison.OrdinalIgnoreCase)
                ? Path.Combine(root, dest, bname + " Model") + Path.DirectorySeparatorChar      // cli46 (Voxelight R208): <bubble> Model (was <bubble> export)
                : Path.Combine(root, "Maps", dest, bname) + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(savePath);
            // -maxtex: an earlier export of this bubble at another texture size -> its textures are saved again (Charm keeps existing files otherwise)
            int prevMax = 0; bool prevExport = false;
            try
            {
                string pj = Path.Combine(savePath, "voxelight_export.json");
                if (!File.Exists(pj) && File.Exists(Path.Combine(savePath, "siva_export.json"))) pj = Path.Combine(savePath, "siva_export.json");   // cli44: exported before the rename
                if (File.Exists(pj)) { prevExport = true; prevMax = JObject.Parse(File.ReadAllText(pj)).Value<int?>("maxtex") ?? 0; }
            }
            catch (Exception) { prevExport = true; prevMax = -1; }
            VoxelightParallel.RewriteTextures = prevExport && prevMax != VoxelightParallel.MaxTex;
            Tag<SBubbleDefinition> def = FileResourcer.Get().GetSchemaTag<SBubbleDefinition>(b.ChildMapReference.Hash);

            // 1. static map (statics, terrain) - as the window's "All Map" first half
            Stopwatch sw = Stopwatch.StartNew();
            Out($"PROGRESS {step}/{total} {bname}: static map");
            Exporter.Get().GetOrCreateGlobalScene();
            VoxelightParallel.ForEach(def.TagData.MapResources, m =>   // maps read on several cores
            {
                var swm = Stopwatch.StartNew();
                MapView.ExportFullMap(m.MapContainer, savePath);
                VoxelightTimes.Add("reading: maps (each; summed over cores)", swm);
            });
            Out($"TIME {sw.Elapsed.TotalSeconds:F1} {bname}: static map - reading the game data");
            Out($"  vertex AO probe (cli47): {VoxelightStaticAO.Probe(savePath)}");      // (before Export: it reads this export's AO tags from the scene)
            var swx = Stopwatch.StartNew();
            Exporter.Get().Export(savePath);
            Out($"TIME {swx.Elapsed.TotalSeconds:F1} {bname}: static map - writing files");
            Out($"  vertex AO (cli36): {VoxelightStaticAO.TakeSummary()}");
            foreach (string l in VoxelightTimes.TakeLines()) Out("  " + l);
            step++; Out($"TIME {sw.Elapsed.TotalSeconds:F1} {bname}: static map");

            // 2. map resources (entities, sky objects, decorators, speedtrees, decals, water, lights, atmosphere ...)
            sw.Restart();
            Out($"PROGRESS {step}/{total} {bname}: map resources");
            Exporter.Get().GetOrCreateGlobalScene();
            VoxelightParallel.ForEach(def.TagData.MapResources, m =>   // maps read on several cores
            {
                List<FileHash> tables = new();
                foreach (SMapDataTableEntry dt in m.MapContainer.TagData.MapDataTables)
                    if (dt.MapDataTable is not null && !tables.Contains(dt.MapDataTable.Hash)) tables.Add(dt.MapDataTable.Hash);
                var swm = Stopwatch.StartNew();
                ActivityMapEntityView.ExportFull(tables, m.MapContainer.Hash.ToString(), savePath);
                VoxelightTimes.Add($"reading: map {m.MapContainer.Hash} ({tables.Count} data tables)", swm);
            });
            Out($"TIME {sw.Elapsed.TotalSeconds:F1} {bname}: map resources - reading the game data");
            var swy = Stopwatch.StartNew();
            Exporter.Get().Export(savePath);
            Out($"TIME {swy.Elapsed.TotalSeconds:F1} {bname}: map resources - writing files");
            Out($"  decorator AO (cli37): {VoxelightStaticAO.TakeSummary()}");
            foreach (string l in VoxelightTimes.TakeLines()) Out("  " + l);
            step++; Out($"TIME {sw.Elapsed.TotalSeconds:F1} {bname}: map resources");

            File.WriteAllText(Path.Combine(savePath, "voxelight_export.json"), JsonConvert.SerializeObject(new
            {
                cli = CliVersion, charm = CharmApp.CurrentVersion.Id, game = Strategy.CurrentStrategy.ToString(),
                destination = act.DestinationName, activity = PackageResourcer.Get().GetActivityName(act.FileHash), activity_hash = act.FileHash.ToString(),
                bubble = b.Name, bubble_hash = b.ChildMapReference.Hash.ToString(), exported = DateTime.UtcNow.ToString("o"),
                maxtex = VoxelightParallel.MaxTex, texfile = VoxelightParallel.RawDds ? "dds" : "png"
            }, Formatting.Indented));
            Out($"  engine scopes (cli47): {VoxelightScopes.Write(savePath)}");
            Out($"  engine pipelines (cli50): {VoxelightScopes.WritePipelines(savePath)}");
            Out($"  skipped map data (cli52): {VoxelightScopes.WriteUnhandled(savePath)}");
            Out($"DONE {savePath}");
        }
        return 0;
    }
}
