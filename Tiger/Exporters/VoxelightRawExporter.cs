using System.Collections.Concurrent;
using Newtonsoft.Json;
using Tiger.Schema;
using Tiger.Schema.Shaders;

namespace Tiger.Exporters;

/// <summary>
/// CharmCLI cli56 (Voxelight R241): the models as the game stores them, for Voxelight's D3D11 model view (a C++ port of Charm.Renderer):
/// per model Raw/&lt;scene type&gt;/&lt;hash&gt;.json (its parts: buffers, index range, topology, vertex layout, mesh / UV transforms, material, stage,
/// group, LOD) and each vertex / index buffer once, Raw/Buffers/&lt;hash&gt;.vb|.ib, the game's own bytes; Rendering/InputLayouts.json the game's
/// vertex layouts (Globals.InputLayouts, as Charm.Renderer's RenderHelpers.GetInputLayout reads them).  With -voxelight only.  Never throws.
/// </summary>
public class VoxelightRawExporter : AbstractExporter
{
    private static readonly ConcurrentDictionary<string, byte> _written = new();

    public override void Export(Exporter.ExportEventArgs args)
    {
        if (!VoxelightParallel.Enabled) return;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        int models = 0, bufs = 0;
        try
        {
            string root = args.OutputDirectory;
            foreach (ExporterScene scene in args.Scenes)
            {
                string dir = Path.Join(root, "Raw", scene.Type.ToString());
                foreach (ExporterMesh mesh in scene.StaticMeshes)
                {
                    if (mesh.Parts.Count == 0) continue;
                    List<object> parts = Parts(mesh, (h, ext, data) => Buf(root, h, ext, data, ref bufs));
                    if (parts.Count == 0) continue;
                    Directory.CreateDirectory(dir);
                    File.WriteAllText(Path.Join(dir, $"{mesh.Hash}.json"), JsonConvert.SerializeObject(new { Hash = mesh.Hash, Parts = parts }, Formatting.Indented));
                    models++;
                }
            }
            Directory.CreateDirectory(Path.Join(root, "Rendering"));
            File.WriteAllText(Path.Join(root, "Rendering", "InputLayouts.json"), JsonConvert.SerializeObject(Globals.Get().InputLayouts, Formatting.Indented));
        }
        catch (Exception e) { Console.WriteLine($"  raw models (cli56): failed: {e.Message}"); }
        VoxelightTimes.Add($"raw models (cli56): {models} models, {bufs} buffers", sw);
    }

    /// <summary>cli58 (Voxelight R243): a model's parts as the Raw manifest lists them; buf(hash, "vb" | "ib", bytes) is called for each buffer
    /// and returns the name the manifest gives it (the export writes the file; the live mode keeps it for the viewer's request).</summary>
    public static List<object> Parts(ExporterMesh mesh, Func<string, string, Func<byte[]>, string> buf)
    {
        var parts = new List<object>();
        foreach (ExporterPart ep in mesh.Parts)
        {
            MeshPart p = ep.MeshPart;
            if (p is null || p.IndexBuffer is null || p.VertexBuffer0 is null) continue;
            parts.Add(new
            {
                Name = ep.Name,
                Index = p.Index, Mesh = (p as Tiger.Schema.Entity.DynamicMeshPart)?.MeshIndex ?? 0, Group = p.GroupIndex, Lod = p.LodCategory.ToString(),
                IB = buf(p.IndexBuffer.Hash.ToString(), "ib", () => p.IndexBuffer.GetReferenceData()),
                IB32 = p.IndexBuffer.TagData.Is32Bit,
                VB0 = buf(p.VertexBuffer0.Hash.ToString(), "vb", () => p.VertexBuffer0.GetReferenceData()),
                VB0Stride = (int)p.VertexBuffer0.TagData.Stride, VB0Type = (int)p.VertexBuffer0.TagData.Type,
                VB1 = p.VertexBuffer1 is null ? null : buf(p.VertexBuffer1.Hash.ToString(), "vb", () => p.VertexBuffer1.GetReferenceData()),
                VB1Stride = p.VertexBuffer1 is null ? 0 : (int)p.VertexBuffer1.TagData.Stride, VB1Type = p.VertexBuffer1 is null ? 0 : (int)p.VertexBuffer1.TagData.Type,
                VBC = p.VertexColorBuffer is null ? null : buf(p.VertexColorBuffer.Hash.ToString(), "vb", () => p.VertexColorBuffer.GetReferenceData()),
                VBCStride = p.VertexColorBuffer is null ? 0 : (int)p.VertexColorBuffer.TagData.Stride, VBCType = p.VertexColorBuffer is null ? 0 : (int)p.VertexColorBuffer.TagData.Type,
                IndexOffset = p.IndexOffset, IndexCount = p.IndexCount,
                Topology = p.PrimitiveType == PrimitiveType.Triangles ? "list" : "strip",
                Layout = p.VertexLayoutIndex, MaxVertexColorIndex = p.MaxVertexColorIndex,
                MeshScale = new[] { p.MeshScale.X, p.MeshScale.Y, p.MeshScale.Z, p.MeshScale.W },
                MeshTransform = new[] { p.MeshTransform.X, p.MeshTransform.Y, p.MeshTransform.Z, p.MeshTransform.W },
                UVTransform = new[] { p.UVTransform.X, p.UVTransform.Y, p.UVTransform.Z, p.UVTransform.W },
                Material = (ep.Material ?? p.Material)?.Hash.ToString() ?? "",
                VertexShader = VsHash(ep.Material ?? p.Material),
                RenderStage = ((ep.Material ?? p.Material)?.RenderStage ?? TfxRenderStage.GenerateGbuffer).ToString(),
            });
        }
        return parts;
    }

    private static string VsHash(Material? m)
    {
        try { return m?.Vertex.Shader?.Hash.ToString() ?? ""; } catch (Exception) { return ""; }
    }

    private static string Buf(string root, string hash, string ext, Func<byte[]> data, ref int n)
    {
        string key = $"{root}|{hash}.{ext}";
        if (_written.TryAdd(key, 0))
        {
            string d = Path.Join(root, "Raw", "Buffers");
            Directory.CreateDirectory(d);
            File.WriteAllBytes(Path.Join(d, $"{hash}.{ext}"), data());
            n++;
        }
        return hash;
    }
}
