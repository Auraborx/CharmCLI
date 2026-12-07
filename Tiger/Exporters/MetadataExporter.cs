using System.Collections.Concurrent;
using Newtonsoft.Json;
using Tiger.Schema;

namespace Tiger.Exporters;

public enum MetadataGame
{
    DESTINY = 0,
    MARATHON = 1
}

// TODO: Clean this up
public class MetadataExporter : AbstractExporter
{
    public override void Export(Exporter.ExportEventArgs args)
    {
        Parallel.ForEach(args.Scenes, scene =>
        {
            MetadataScene metadataScene = new(scene, args);
            metadataScene.WriteToFile(args);
        });
    }
}

class MetadataScene
{
    private ConfigSubsystem _charmConfig = ConfigSubsystem.Get();
    private readonly ConcurrentDictionary<string, dynamic> _config = new();
    private readonly ExportType _exportType;
    private readonly DataExportType _dataExportType;
    private readonly MemoryStream _ao = new();   // CharmCLI cli36: the copies' vertex AO, written as <MeshName>_ao.bin next to the cfg

    public MetadataScene(ExporterScene scene, Exporter.ExportEventArgs args)
    {
        ConcurrentDictionary<string, JsonPart> parts = new();
        _config.TryAdd("Parts", parts);
        ConcurrentDictionary<string, ConcurrentBag<JsonInstance>> instances = new();
        _config.TryAdd("Instances", instances);
        ConcurrentDictionary<string, ConcurrentBag<string>> terrainDyemaps = new();
        _config.TryAdd("TerrainDyemaps", terrainDyemaps);

        if (ConfigSubsystem.Get().GetUnrealInteropEnabled())
        {
            SetUnrealInteropPath(ConfigSubsystem.Get().GetUnrealInteropPath());
        }

        _exportType = scene.Type;
        _dataExportType = scene.DataType;
        SetType(_exportType, _dataExportType);
        SetMeshName(scene.Name);

        _config.TryAdd("Game", MetadataGame.DESTINY);
        _config["UnifiedAssets"] = _charmConfig.GetSingleFolderMapAssetsEnabled();
        if (_charmConfig.GetSingleFolderMapAssetsEnabled() && scene.DataType == DataExportType.Map)
        {
            _config["AssetsPath"] = Path.Join(_charmConfig.GetExportSavePath(), $"Maps/Assets/").Replace("\\", "/");
        }
        else
        {
            if (args.AggregateOutput)
                _config["AssetsPath"] = args.OutputDirectory.Replace("\\", "/");
            else
                _config["AssetsPath"] = (scene.DataType == DataExportType.Map ? args.OutputDirectory : Path.Join(args.OutputDirectory, scene.Name)).Replace("\\", "/");
        }

        foreach (ExporterMesh mesh in scene.StaticMeshes)
        {
            foreach (ExporterPart part in mesh.Parts)
            {
                AddPart(part, part.Name);
            }
        }

        foreach (ExporterMesh mesh in scene.TerrainMeshes)
        {
            foreach (ExporterPart part in mesh.Parts)
            {
                AddPart(part, part.Name);
            }
        }

        // CharmCLI cli39 (Voxelight): each terrain group's baked AO (the terrain vertex shader reads t1[vertex id + the group's offset]). Charm's
        // FBX route (FbxExporter.AddVertexAO) never reaches FBX files that already exist, so it goes in <MeshName>_ao.bin like the statics' AO:
        // TerrainAO[terrain hash][group index] = [offset, count], one byte per vertex of <hash>_<group>.fbx.
        foreach (ExporterMesh mesh in scene.TerrainMeshes)
        {
            byte[]? tao = VoxelightStaticAO.ForTerrain(mesh);
            if (tao is null) continue;
            _config.TryAdd("TerrainAO", new Dictionary<string, Dictionary<string, long[]>>());
            var byHash = (Dictionary<string, Dictionary<string, long[]>>)_config["TerrainAO"];
            if (!byHash.TryGetValue(mesh.Hash, out var byGroup)) { byGroup = new(); byHash[mesh.Hash] = byGroup; }
            byGroup[mesh.Index.ToString()] = new[] { _ao.Length, (long)tao.Length };
            _ao.Write(tao, 0, tao.Length);
        }

        Dictionary<string, ExporterMesh> staticMeshes = new();   // CharmCLI cli36: each static model's exported parts, for its copies' AO
        foreach (ExporterMesh m in scene.StaticMeshes) staticMeshes.TryAdd(m.Hash, m);
        foreach (KeyValuePair<string, List<Transform>> meshInstanced in scene.StaticMeshInstances)
        {
            AddInstanced(meshInstanced.Key, meshInstanced.Value, staticMeshes.GetValueOrDefault(meshInstanced.Key));
        }
        foreach (KeyValuePair<string, List<Transform>> meshInstanced in scene.EntityInstances)
        {
            AddInstanced(meshInstanced.Key, meshInstanced.Value);
        }

        foreach (ExporterEntity entityMesh in scene.Entities)
        {
            foreach (ExporterPart part in entityMesh.Mesh.Parts)
            {
                AddPart(part, part.Name, new MapTransform()
                {
                    Translation = entityMesh.TranslationOffset,
                    Rotation = entityMesh.RotationOffset
                });
            }
        }

        foreach (KeyValuePair<string, List<FileHash>> dyemaps in scene.TerrainDyemaps)
        {
            foreach (FileHash dyemap in dyemaps.Value)
                AddTerrainDyemap(dyemaps.Key, dyemap);
        }
    }

    public void AddPart(ExporterPart part, string partName, MapTransform? offset = null)
    {
        if (!_config["Parts"].ContainsKey(part.SubName))
        {
            var meshPart = part.MeshPart;
            var jsonPart = new JsonPart
            {
                TranslationOffset = new float[] { 0, 0, 0 },
                RotationOffset = new float[] { 0, 0, 0, 1 },
                PartMaterials = new Dictionary<string, string>()
            };

            if (meshPart is not null)
                jsonPart.Misc = new()
                {
                    VertexScale = meshPart.VertexScale.ToFloatArray(),
                    VertexOffset = meshPart.VertexOffset.ToFloatArray(),
                };

            if (offset is not null)
            {
                var trans = offset.Value.Translation;
                var rot = offset.Value.Rotation;
                jsonPart.TranslationOffset = new float[] { trans.X, trans.Y, trans.Z };
                jsonPart.RotationOffset = new float[] { rot.X, rot.Y, rot.Z, rot.W };
            }

            _config["Parts"][part.SubName] = jsonPart;
        }

        _config["Parts"][part.SubName].PartMaterials[partName] = part.Material?.Hash ?? "";
    }

    public void SetType(ExportType type, DataExportType datatype)
    {
        _config["Type"] = type.ToString();
        _config["ExportType"] = datatype.ToString();
    }

    public void SetMeshName(string meshName)
    {
        _config["MeshName"] = meshName;
    }

    public void SetUnrealInteropPath(string interopPath)
    {
        _config["UnrealInteropPath"] = new string(interopPath.Split("\\Content").Last().ToArray()).TrimStart('\\');
        if (_config["UnrealInteropPath"] == "")
        {
            _config["UnrealInteropPath"] = "Content";
        }
    }

    /// <summary>Lists a model's copies in the cfg.</summary>
    /// Precondition:  transforms are meshHash's copies; mesh is that static model as exported, or null (entities, or not in this scene).
    /// Postcondition: one JsonInstance per copy under Instances[meshHash]; a copy with baked vertex AO (CharmCLI cli36) also gets
    ///                AO = [offset, count] in <MeshName>_ao.bin (one byte per FBX vertex) and AOOne = true when count is 1 for the whole copy;
    ///                AOStride = 4 for a decorator copy (cli37: its entry is 4 equal bytes, read by the shader as RGBA); DecoColor = a decorator
    ///                copy's decoded per-copy colour (cli38).
    public void AddInstanced(string meshHash, List<Transform> transforms, ExporterMesh? mesh = null)
    {
        if (!_config["Instances"].ContainsKey(meshHash))
        {
            _config["Instances"][meshHash] = new ConcurrentBag<JsonInstance>();
        }
        foreach (Transform transform in transforms)
        {
            var (ao, aoStride) = VoxelightStaticAO.ForCopy(mesh, transform);     // (decorator copies: no mesh, one value)
            long[]? aoAt = null;
            if (ao is not null) { aoAt = new[] { _ao.Length, (long)ao.Length }; _ao.Write(ao, 0, ao.Length); }
            _config["Instances"][meshHash].Add(new JsonInstance
            {
                Translation = new[] { transform.Position.X, transform.Position.Y, transform.Position.Z },
                Rotation = new[] { transform.Quaternion.X, transform.Quaternion.Y, transform.Quaternion.Z, transform.Quaternion.W },
                Scale = new[] { transform.Scale.X, transform.Scale.Y, transform.Scale.Z },
                Order = transform.Order,
                AO = aoAt,
                AOOne = ao is not null && transform.AOOne ? true : null,
                AOStride = ao is not null && aoStride != 1 ? aoStride : null,
                DecoColor = transform.DecoColor
            });
        }
    }

    // TODO: Maybe remove?
    public void AddTerrainDyemap(string modelHash, FileHash dyemapHash)
    {
        if (!_config["TerrainDyemaps"].ContainsKey(modelHash))
        {
            _config["TerrainDyemaps"][modelHash] = new ConcurrentBag<string>();
        }
        _config["TerrainDyemaps"][modelHash].Add(dyemapHash);
    }

    public void WriteToFile(Exporter.ExportEventArgs args)
    {
        string path = args.OutputDirectory;

        if (_config["Instances"].Count == 0
            && _config["Parts"].Count == 0)
            return; //Dont export if theres nothing in the cfg (this is kind of a mess though)

        if (!args.AggregateOutput)
        {
            if (_dataExportType is DataExportType.Individual)
            {
                path = Path.Join(path, _config["MeshName"]);
            }
            else if (_dataExportType is DataExportType.Map)
            {
                path = Path.Join(path, "Maps");
            }
            //else if (_exportType is ExportType.StaticInMap or ExportType.EntityInMap)
            //{
            //    return;
            //}
        }

        string s = JsonConvert.SerializeObject(_config, Formatting.Indented);
        if (_config.ContainsKey("MeshName"))
            File.WriteAllText($"{path}/{_config["MeshName"]}_info.cfg", s);
        else
            File.WriteAllText($"{path}/info.cfg", s);
        if (_ao.Length > 0)   // CharmCLI cli36: the copies' vertex AO (offsets in the cfg's Instances[..].AO)
            File.WriteAllBytes(_config.ContainsKey("MeshName") ? $"{path}/{_config["MeshName"]}_ao.bin" : $"{path}/ao.bin", _ao.ToArray());
    }

    public struct JsonPart
    {
        public float[] TranslationOffset;
        public float[] RotationOffset;  // Quaternion
        public JsonMisc Misc;
        public Dictionary<string, string> PartMaterials;
    }

    public struct JsonInstance
    {
        public float[] Translation;
        public float[] Rotation;  // Quaternion
        public float[] Scale;
        public float Order;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public long[]? AO;     // CharmCLI cli36: [offset, count] in <MeshName>_ao.bin
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public bool? AOOne;    // CharmCLI cli36: one AO value for the whole copy
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public float[]? DecoColor;  // CharmCLI cli38: a decorator copy's decoded per-copy colour (4 values)
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public int? AOStride;  // CharmCLI cli37: the AO buffer's entry size when not 1 (decorators: 4 equal bytes, RGBA)
    }

    public struct JsonMisc
    {
        public float[] VertexScale;
        public float[] VertexOffset;
    }
}
