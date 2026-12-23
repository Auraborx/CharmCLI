using System.Collections.Concurrent;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Tiger.Schema;
using Tiger.Schema.Entity;
using static Tiger.Exporters.MetadataScene;

namespace Tiger.Exporters;

public class GlobalExporter : AbstractExporter
{
    private GlobalExporterScene GlobalScene => Exporter.Get().GetGlobalScene();
    private ConfigSubsystem _config => ConfigSubsystem.Get();
    private string SavePath;

    public override void Export(Exporter.ExportEventArgs args)
    {
        SavePath = args.AggregateOutput ? args.OutputDirectory : Path.Join(args.OutputDirectory, $"Maps");

        ExportAtmosphere();
        ExportLensFlares();
        ExportCubemaps();
        ExportLights();
        ExportDecals();
        ExportGlobalChannels();
    }

    // ---- CharmCLI cli59 (Voxelight R243): the live mode runs these same exporters with LiveSink set - the json each would write goes to the sink
    // (file name -> text) and nothing is written to disk (no folders, no textures: the viewer reads those from the packages).
    public static ConcurrentDictionary<string, string>? LiveSink;
    private static void MkDir(string path) { if (LiveSink == null) Directory.CreateDirectory(path); }
    private static void Put(string dir, string name, string text) { if (LiveSink != null) LiveSink[name] = text; else File.WriteAllText($"{dir}/{name}", text); }

    /// <summary>cli59: Atmosphere.json, LensFlares.json, Cubemaps.json, Lights.json, Decals.json as an export of the current global scene would write
    /// them, returned instead of written.  Precondition: the global scene holds the map's records (the live map op fills it).</summary>
    public static Dictionary<string, string> ExportLive()
    {
        var sink = new ConcurrentDictionary<string, string>();
        LiveSink = sink;
        try
        {
            var g = new GlobalExporter { SavePath = "" };
            foreach (Action a in new Action[] { g.ExportAtmosphere, g.ExportLensFlares, g.ExportCubemaps, g.ExportLights, g.ExportDecals })
                try { a(); } catch (Exception e) { sink[$"_error_{a.Method.Name}"] = e.Message; }
        }
        finally { LiveSink = null; }
        return sink.ToDictionary(kv => kv.Key, kv => kv.Value);
    }

    private void ExportAtmosphere()
    {
        if (Exporter.Get().GetOrCreateGlobalScene().TryGetItem<SMapAtmosphere>(out SMapAtmosphere atmosphere))
        {
            List<Texture> AtmosTextures = new();
            if (atmosphere.Lookup0 != null)
                AtmosTextures.Add(atmosphere.Lookup0);
            if (atmosphere.Lookup1 != null)
                AtmosTextures.Add(atmosphere.Lookup1);
            if (atmosphere.Lookup2 != null)
                AtmosTextures.Add(atmosphere.Lookup2);
            if (atmosphere.Lookup3 != null)
                AtmosTextures.Add(atmosphere.Lookup3);
            if (atmosphere.Lookup4 != null)
                AtmosTextures.Add(atmosphere.Lookup4);

            // TODO, stitch together D1 atmos textures to resemble D2
            //foreach (var tex in atmosphere.D1Lookup)
            //{
            //    tex.Load();
            //    AtmosTextures.Add(tex);
            //}

            string texSavePath = $"{SavePath}/Textures/Atmosphere";
            MkDir(texSavePath);

            foreach (Texture tex in LiveSink != null ? new List<Texture>() : AtmosTextures)   // (cli59 live: none written) cli47 (Voxelight R132): the atmosphere lookups are written too (small; the fog / sky colour)
            {
                // Not ideal but it works
                TextureExporter.SaveTextureToFile($"{texSavePath}/{tex.Hash}", tex.IsVolume() ? Texture.FlattenVolume(tex.GetScratchImage(true)) : tex.GetScratchImage());
                if (_config.GetSBoxExportEnabled())
                    Source2Handler.SaveVTEX(tex, $"{texSavePath}", "Atmosphere");
            }

            string dataSavePath = $"{SavePath}/Rendering";
            MkDir(dataSavePath);

            AtmosphereData data = new()
            {
                Raw = atmosphere.VoxelightRaw,      // CharmCLI cli52: the whole record (Voxelight R132)
                Texture0 = atmosphere.Lookup0?.Hash ?? "",
                Texture1 = atmosphere.Lookup1?.Hash ?? "",
                Texture2 = atmosphere.Lookup2?.Hash ?? "",
                Texture3 = atmosphere.Lookup3?.Hash ?? "",
                Texture4 = atmosphere.Lookup4?.Hash ?? "",

                UnkD8 = atmosphere.UnkD8,
                UnkE8 = atmosphere.UnkE8,
                UnkF8 = atmosphere.UnkF8,
                Unk108 = atmosphere.Unk108,
            };

            if (Exporter.Get().GetOrCreateGlobalScene().TryGetItem<S80806A71>(out S80806A71 dayCycle))
            {
                data.DayCycle = new()
                {
                    Seconds = dayCycle.Unk14,
                    Unk1 = dayCycle.Unk18,
                    DayCycleRotations = new()
                };

                if (dayCycle.Unk10 is not null)
                {
                    data.DayCycle.Unk2 = dayCycle.Unk10.TagData.Unk00;

                    var tags = new[] { dayCycle.Unk10.TagData.Unk10, dayCycle.Unk10.TagData.Unk14, dayCycle.Unk10.TagData.Unk18, dayCycle.Unk10.TagData.Unk1C };
                    foreach (var tag in tags.Where(x => x is not null))
                    {
                        data.DayCycle.DayCycleRotations.Add(new DayCycleRotation()
                        {
                            Unk1 = tag.TagData.Unk08,
                            Unk2 = tag.TagData.Unk0C,
                            Rotations = tag.TagData.Unk30.Enumerate(tag.GetReader()).Select(x => x.Vec).ToList()
                        });
                    }
                }
            }

            var jsonSettings = new JsonSerializerSettings
            {
                Formatting = Formatting.Indented,
                Converters = new List<JsonConverter> { new StringEnumConverter() }
            };
            Put(dataSavePath, "Atmosphere.json", JsonConvert.SerializeObject(data, jsonSettings));
        }
    }

    private void ExportLensFlares()
    {
        if (GlobalScene.Any<LensFlare>())
        {
            ConcurrentDictionary<FileHash, LensFlareData> data = new();
            string dataSavePath = $"{SavePath}/Rendering";
            MkDir(dataSavePath);

            foreach (LensFlare lensFlare in GlobalScene.GetAllOfType<LensFlare>())
            {
                LensFlareData lensFlareData = data.GetOrAdd(lensFlare.Hash, _ => new LensFlareData
                {
                    Instances = new(),
                    Materials = lensFlare.Materials.Select(x => x.ToString()).ToList()
                });

                lensFlareData.Instances.Add(new JsonInstance
                {
                    Translation = new[] { lensFlare.Transform.Translation.X, lensFlare.Transform.Translation.Y, lensFlare.Transform.Translation.Z },
                    Rotation = new[] { lensFlare.Transform.Rotation.X, lensFlare.Transform.Rotation.Y, lensFlare.Transform.Rotation.Z, lensFlare.Transform.Rotation.W },
                    Scale = new[] { lensFlare.Transform.Translation.W, lensFlare.Transform.Translation.W, lensFlare.Transform.Translation.W }
                });
            }

            Put(dataSavePath, "LensFlares.json", JsonConvert.SerializeObject(data, Formatting.Indented));
        }
    }

    private void ExportCubemaps()
    {
        if (GlobalScene.Any<Cubemap>())
        {
            ConcurrentDictionary<string, CubemapData> data = new();
            string dataSavePath = $"{SavePath}/Rendering";
            MkDir(dataSavePath);

            List<Texture> textures = new();
            string texSavePath = $"{SavePath}/Textures/Cubemaps";
            MkDir(texSavePath);

            foreach (Cubemap cubemapEntry in GlobalScene.GetAllOfType<Cubemap>())
            {
                var position = cubemapEntry.CubemapTransform.Translation;
                var rotation = cubemapEntry.CubemapTransform.Rotation;

                SMapCubemapResource cubemap = cubemapEntry.CubemapEntry;
                string name = cubemap.CubemapName != null ? cubemap.CubemapName.Value : $"Cubemap_{cubemap.WorldID:X}";
                _ = data.GetOrAdd(name, _ => new CubemapData
                {
                    Transform = new JsonInstance
                    {
                        Translation = new[] { position.X, position.Y, position.Z },
                        Rotation = new[] { rotation.X, rotation.Y, rotation.Z, rotation.W },
                        Scale = new[] { cubemap.CubemapSize.X, cubemap.CubemapSize.Y, cubemap.CubemapSize.Z, }
                    },
                    CubemapTexture = cubemap.CubemapTexture != null ? cubemap.CubemapTexture.Hash : "",
                    CubemapIBLTexture = cubemap.CubemapIBLTexture != null ? cubemap.CubemapIBLTexture.Hash : "",
                    CubemapShape = cubemapEntry.Shape.ToString(),
                    Raw = cubemap.VoxelightRaw,      // CharmCLI cli51: the record's raw words (Voxelight R132: probe-lighting constants)
                    FaceColours = VoxelightParallel.Enabled ? CubeFaceColours(cubemap.CubemapTexture) : null      // CharmCLI cli55
                });

                if (cubemap.CubemapTexture != null)
                    textures.Add(cubemap.CubemapTexture);
                if (cubemap.CubemapIBLTexture != null)
                    textures.Add(cubemap.CubemapIBLTexture);
            }

            // cli47 (Voxelight R132): the IBL (diffuse light) cubemaps are written even when unused textures are skipped - the map's ambient light
            // per zone (Correction Labs: the dark blue); the big reflection cubemaps still only with -alltextures
            var ibl = new HashSet<string>(GlobalScene.GetAllOfType<Cubemap>().Where(c => c.CubemapEntry.CubemapIBLTexture != null).Select(c => c.CubemapEntry.CubemapIBLTexture.Hash.ToString()));
            foreach (Texture tex in LiveSink != null ? new List<Texture>() : VoxelightParallel.SkipUnusedTextures ? textures.Where(t => t is not null && ibl.Contains(t.Hash.ToString())).DistinctBy(t => t.Hash.ToString()).ToList() : textures)   // CharmCLI: Voxelight reads Cubemaps.json + the IBL cubemaps
            {
                if (tex is null)
                    continue;

                TextureExporter.SaveTextureToFile($"{texSavePath}/{tex.Hash}", tex.IsVolume() ? Texture.FlattenVolume(tex.GetScratchImage(true)) : Texture.FlattenCubemap(tex.GetScratchImage()));
                if (ibl.Contains(tex.Hash.ToString()))      // cli49 (Voxelight R132): the light itself is HDR - the PNG (and cli48's decoded DDS, 8-bit) clip it to white;
                    File.WriteAllBytes($"{texSavePath}/{tex.Hash}.raw.dds", tex.GetDDSBytes(tex.TagData.GetFormat()));      // written as the game stores it (its own format, all faces and mips)
                if (_config.GetSBoxExportEnabled())
                    Source2Handler.SaveVTEX(tex, $"{texSavePath}", "Cubemaps");
            }

            Put(dataSavePath, "Cubemaps.json", JsonConvert.SerializeObject(data, Formatting.Indented));
        }
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _lightTech = new();      // CharmCLI cli54
    private void ExportLights()
    {
        if (GlobalScene.Any<Lights.LightData>())
        {
            ConcurrentDictionary<string, LightData> data = new();
            string dataSavePath = $"{SavePath}/Rendering";
            MkDir(dataSavePath);

            List<Texture> textures = new();
            string texSavePath = $"{SavePath}/Textures/Lights";
            MkDir(texSavePath);

            foreach (Lights.LightData light in GlobalScene.GetAllOfType<Lights.LightData>())
            {
                // this is so stupid...but ensures theres no accidental overwrites with mismatches
                uint hash = Helpers.Fnv1a32($"{light.LightType}{light.Material}{light.Hash}");
                LightData lightData = data.GetOrAdd($"{light.LightType}_{hash.ToString("X")}", _ => new LightData
                {
                    Type = light.LightType.ToString(),
                    Instances = new(),
                    Color = new[] { light.Color.X, light.Color.Y, light.Color.Z, light.Color.W },
                    Attenuation = light.Attenuation,
                    Cookie = light.Cookie ?? "",
                    Bytecode = light.Bytecode.ToList(),
                    BytecodeConstants = light.BytecodeConstants,
                    Hashes = new[] { $"{light.Hash}", $"{light.Material}" },
                    Techniques = (light.Techniques ?? Array.Empty<FileHash>()).Select(t => t is null || !t.IsValid() ? "" : t.ToString()).ToArray()      // CharmCLI cli54
                });
                if (LiveSink == null && VoxelightParallel.Enabled && light.Techniques != null)      // CharmCLI cli54 (Voxelight R132): the light's programs (lighting, volumetrics = its fog, probe)
                    foreach (FileHash t in light.Techniques)
                        if (t is not null && t.IsValid() && _lightTech.TryAdd(t.ToString(), 0))
                            try { FileResourcer.Get().GetFile<Tiger.Schema.Shaders.Material>(t)?.Export($"{SavePath}/Rendering/LightTechniques"); } catch (Exception) { }

                lightData.Instances.Add(new JsonInstance
                {
                    Translation = new[] { light.Transform.Position.X, light.Transform.Position.Y, light.Transform.Position.Z },
                    Rotation = new[] { light.Transform.Quaternion.X, light.Transform.Quaternion.Y, light.Transform.Quaternion.Z, light.Transform.Quaternion.W },
                    Scale = new[] { light.Size.X, light.Size.Y, light.Size.Z },
                });

                if (light.Cookie != null)
                    textures.Add(new Texture(light.Cookie));
            }

            foreach (Texture tex in LiveSink != null || VoxelightParallel.SkipUnusedTextures ? new List<Texture>() : textures)   // CharmCLI: Voxelight reads only Lights.json
            {
                if (tex is null)
                    continue;

                tex.SavetoFile($"{texSavePath}/{tex.Hash}");
                if (_config.GetSBoxExportEnabled())
                    Source2Handler.SaveVTEX(tex, $"{texSavePath}", "Lights");
            }
            var jsonSettings = new JsonSerializerSettings
            {
                Formatting = Formatting.Indented,
                Converters = new List<JsonConverter> { new StringEnumConverter() }
            };
            Put(dataSavePath, "Lights.json", JsonConvert.SerializeObject(data, jsonSettings));
        }
    }

    private void ExportDecals()
    {
        if (GlobalScene.Any<Decals>())
        {
            ConcurrentDictionary<FileHash, DecalsData> data = new();
            string dataSavePath = $"{SavePath}/Rendering";
            MkDir(dataSavePath);

            foreach (Decals decal in GlobalScene.GetAllOfType<Decals>())
            {
                List<Transform> transforms = decal.GetTransforms();
                foreach (S80806963 instance in decal.TagData.DecalResources.Enumerate(decal.GetReader()))
                {
                    for (int i = instance.StartIndex; i < instance.StartIndex + instance.Count; i++)
                    {
                        Vector3 loc = transforms[i].Position;
                        Vector4 rot = transforms[i].Quaternion;
                        Vector3 scale = transforms[i].Scale;

                        DecalsData decalData = data.GetOrAdd(instance.Material.Hash, _ => new DecalsData
                        {
                            Instances = new(),
                        });

                        decalData.Instances.Add(new JsonInstance
                        {
                            Translation = new[] { loc.X, loc.Y, loc.Z },
                            Rotation = new[] { rot.X, rot.Y, rot.Z, rot.W },
                            Scale = new[] { scale.X, scale.Y, scale.Z }
                        });
                    }
                }
            }

            Put(dataSavePath, "Decals.json", JsonConvert.SerializeObject(data, Formatting.Indented));
        }
    }

    private void ExportGlobalChannels()
    {
        if (GlobalScene.Any<EntityComponent>())
        {
            string dataSavePath = $"{SavePath}/Rendering";
            Directory.CreateDirectory(dataSavePath);
            object channels = BuildGlobalChannels(GlobalScene.GetAllOfType<EntityComponent>(), SavePath);
            File.WriteAllText($"{dataSavePath}/GlobalChannels.json", JsonConvert.SerializeObject(channels, Formatting.Indented));
        }
    }

    /// <summary>CharmCLI cli58 (Voxelight R243): the global channels as GlobalChannels.json holds them (the defaults, overwritten by the map's own
    /// sequencer programs).  savePath null: the LUT texture is not saved (Voxelight's live mode reads it from the packages).</summary>
    public static object BuildGlobalChannels(IEnumerable<EntityComponent> components, string? savePath)
    {
            Dictionary<string, GlobalChannelData> channels = new();

            var defaults = Globals.Get().GlobalChannelDefaults;

            // Just gonna export all channels
            foreach (var defaultChannel in defaults)
            {
                channels.TryAdd(defaultChannel.Key, new GlobalChannelData
                {
                    Name = GlobalChannels.KnownChannelNames.TryGetValue(defaultChannel.Key.Hash32, out string name) ? name : defaultChannel.Key.ToString(),
                    Index = defaults.Keys.ToList().IndexOf(defaultChannel.Key),
                    Bytecode = new List<byte>(), // No bytecode for defaults
                    Constants = new List<Vector4> { defaultChannel.Value } // Default value
                });
            }

            // Overwrites defaults with any from the scene
            foreach (EntityComponent resource in components)
            {
                switch (resource.TagData.Unk10.GetValue(resource.GetReader()))
                {
                    case S80809479:
                        var globals = ((S80808179)resource.TagData.Unk18.GetValue(resource.GetReader()));
                        DynamicArray<S808091F1> map = globals.Array1;
                        map.AddRange(globals.Array2);

                        foreach (S808091F1 entry in map)
                        {
                            if (entry.Unk10.GetValue(resource.GetReader()) is S808091D1 global)
                            {
                                var id = globals.Array3[global.ChannelIndex].ID;

                                if (channels.ContainsKey(id))
                                {
                                    channels[id] = new GlobalChannelData
                                    {
                                        Name = GlobalChannels.KnownChannelNames.TryGetValue(id.Hash32, out string name) ? name : id.ToString(),
                                        Index = Globals.Get().GlobalChannelDefaults.Keys.ToList().IndexOf(id),
                                        Bytecode = global.UnkBytecode.Select(x => x.Value).ToList(),
                                        Constants = global.Values.Select(x => x.Vec).ToList()
                                    };
                                }
                                else
                                {
                                    // Idk what to do with these, so just gonna skip for now
                                }
                            }
                            else if (entry.Unk10.GetValue(resource.GetReader()) is S808091CF lut)
                            {
                                if (lut.Unk28 is null || lut.Unk28.TagData.LUT is null || channels.ContainsKey("LUT"))
                                    continue;

                                if (savePath != null)
                                {
                                    Directory.CreateDirectory($"{savePath}/Textures/LUT");
                                    lut.Unk28.TagData.LUT.SavetoFile($"{savePath}/Textures/LUT/{lut.Unk28.TagData.LUT.Hash}");      // cli47 (Voxelight R132): the colour grading LUT, always

                                    Source2Handler.SaveVTEX(
                                        lut.Unk28.TagData.LUT,
                                        new VTEX
                                        {
                                            OutputFormat = "RGBA8888",
                                            OutputTypeString = "2D"
                                        },
                                        $"{savePath}/Textures/LUT/",
                                        "LUT");
                                }

                                // TODO move out of global channels when theres more general stuff to export
                                channels.TryAdd("LUT", new GlobalChannelData
                                {
                                    Name = $"{lut.Unk28.TagData.LUT.Hash}",
                                    Index = -1
                                });
                            }
                        }
                        break;
                }

                //System.Console.WriteLine($"\t-{globals.Unk00}: Index {globals.ChannelIndex}");

                //TfxBytecodeInterpreter bytecode = new(TfxBytecodeOp.ParseAll(globals.UnkBytecode));
                //System.Console.WriteLine($"\t-Bytecode ops ({bytecode.Opcodes.Count})");
                //foreach (var op in bytecode.Opcodes)
                //{
                //    System.Console.WriteLine($"\t\t--{op.op}");
                //}
                //System.Console.WriteLine($"\t-Values ({globals.Values.Count})");
                //foreach (var value in globals.Values)
                //{
                //    System.Console.WriteLine($"\t\t--{value.Vec.ToString()}");
                //}
            }

            return channels;
    }

    private struct AtmosphereData
    {
        public string Texture0;
        public string Texture1;
        public string Texture2;
        public string Texture3;
        public string Texture4;

        public Vector4 UnkD8;
        public Vector4 UnkE8;
        public Vector4 UnkF8;
        public Vector4 Unk108;
        public uint[] Raw;      // CharmCLI cli52

        public DayCycleData DayCycle;
    }

    private struct DayCycleData
    {
        public float Seconds;
        public float Unk1;
        public Vector4 Unk2;
        public List<DayCycleRotation> DayCycleRotations;
    }

    private struct DayCycleRotation
    {
        public float Unk1;
        public float Unk2;
        public List<Vector4> Rotations;
    }

    private struct DecalsData
    {
        public List<JsonInstance> Instances;
    }

    private struct LensFlareData
    {
        public List<JsonInstance> Instances;
        public List<string> Materials;
    }

    private struct CubemapData
    {
        public JsonInstance Transform;
        public string CubemapTexture;
        public string CubemapIBLTexture;
        public string CubemapShape;
        public uint[] Raw;
        public float[][] FaceColours;   // CharmCLI cli55: the cubemap's 6 faces (+x -x +y -y +z -z) averaged at mip 8 (the probe shader samples 8.5), linear float RGBA
    }

    // CharmCLI cli55 (Voxelight R132): the light-probe shader multiplies each probe by the volume's cubemap sampled along the 6 axes at mip 8.5 -
    // i.e. about each face's average.  Decoded to float (BC6H keeps its HDR), averaged per face at mip min(8, last).  Never throws (null on failure).
    private static float[][] CubeFaceColours(Texture tex)
    {
        try
        {
            if (tex is null) return null;
            DirectXTexNet.DXGI_FORMAT fmt = tex.TagData.GetFormat();
            byte[] dds = tex.GetDDSBytes(fmt);
            var h = System.Runtime.InteropServices.GCHandle.Alloc(dds, System.Runtime.InteropServices.GCHandleType.Pinned);
            DirectXTexNet.ScratchImage img;
            try { img = DirectXTexNet.TexHelper.Instance.LoadFromDDSMemory(h.AddrOfPinnedObject(), dds.Length, DirectXTexNet.DDS_FLAGS.NONE); }
            finally { h.Free(); }
            using (img)
            {
                var md = img.GetMetadata();
                if (md.ArraySize < 6) return null;
                DirectXTexNet.ScratchImage f32 = DirectXTexNet.TexHelper.Instance.IsCompressed(md.Format)
                    ? img.Decompress(DirectXTexNet.DXGI_FORMAT.R32G32B32A32_FLOAT)
                    : img.Convert(DirectXTexNet.DXGI_FORMAT.R32G32B32A32_FLOAT, DirectXTexNet.TEX_FILTER_FLAGS.DEFAULT, 0.5f);
                using (f32)
                {
                    int mip = Math.Min(8, (int)md.MipLevels - 1);
                    var outc = new float[6][];
                    for (int face = 0; face < 6; face++)
                    {
                        var im = f32.GetImage(mip, face, 0);
                        int w = (int)im.Width, hgt = (int)im.Height; long pitch = im.RowPitch;
                        var row = new float[w * 4]; double r = 0, g = 0, b = 0, a = 0;
                        for (int y = 0; y < hgt; y++)
                        {
                            System.Runtime.InteropServices.Marshal.Copy(im.Pixels + (nint)(y * pitch), row, 0, w * 4);
                            for (int x = 0; x < w; x++) { r += row[x * 4]; g += row[x * 4 + 1]; b += row[x * 4 + 2]; a += row[x * 4 + 3]; }
                        }
                        double n = Math.Max(1, w * hgt);
                        outc[face] = new[] { (float)(r / n), (float)(g / n), (float)(b / n), (float)(a / n) };
                    }
                    return outc;
                }
            }
        }
        catch (Exception) { return null; }
    }

    private struct LightData
    {
        public string Type;
        public List<JsonInstance> Instances;
        public float[] Color;
        public float Attenuation;
        public string Cookie;
        public List<byte> Bytecode;
        public Vector4[] BytecodeConstants;
        public string[] Hashes; // Stupid but could be useful for debugging/finding if needed
        public string[] Techniques;     // CharmCLI cli54: Shading, then the light's other techniques ("" = none); exported in Rendering/LightTechniques
    }

    private struct GlobalChannelData
    {
        public string Name;
        public int Index;
        public List<byte> Bytecode;
        public List<Vector4> Constants;
    }
}
