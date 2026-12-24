using System.Numerics;
using System.IO.Compression;
using UABEAvalonia;
using UABEAvalonia.BoneEditor;
using UABEAvalonia.Studio;
using System.Text;
using System.Text.Json;
using System.Buffers.Binary;

int passed = 0;
var original = new BonePose(new Vector3(1, 2, 3), Quaternion.Identity, new Vector3(2, 3, 4));

void Require(bool condition, string message)
{
    if (!condition) throw new Exception(message);
    passed++;
}
BonePose Preview(string input, BonePose? from = null)
{
    if (!BoneCommands.TryPreview(input, from ?? original, out var next, out var reason))
        throw new Exception($"Expected valid instruction: {input}. {reason}");
    return next;
}
void Reject(string input, BonePose? from = null)
{
    var pose = from ?? original;
    Require(!BoneCommands.TryPreview(input, pose, out var result, out _), $"Should reject: {input}");
    Require(result == pose, $"Invalid instruction altered state: {input}");
}

var moved = Preview("mueve en el eje Y 0,2 unidades");
Require(Math.Abs(moved.Position.Y - 2.2f) < 1e-6 && moved.Position.X == 1 && moved.Position.Z == 3, "relative move");
Require(moved.Rotation == original.Rotation && moved.Scale == original.Scale, "move preserves rotation/scale");
Require(Preview("desplaza x -0.5").Position == new Vector3(.5f,2,3), "signed move");
Require(Preview("Fija la posición X a 1,5").Position == new Vector3(1.5f,2,3), "absolute position");
Require(Preview("pon posición z = 0").Position == new Vector3(1,2,0), "set via equals");
Require(Preview("mueve x 2", moved).Position == new Vector3(3,2.2f,3), "use current, not baseline");

var turned = Preview("gira alrededor del eje Z 90 grados");
Require(Vector3.Distance(Vector3.Transform(Vector3.UnitX, turned.Rotation), Vector3.UnitY) < 1e-5, "degrees to quaternion");
Require(turned.Position == original.Position && turned.Scale == original.Scale, "rotation preserves other fields");
Require(Math.Abs(turned.Rotation.LengthSquared() - 1f) < 1e-5, "normalized rotation");
Require(Preview("rota z 360 grados", turned) == turned, "full revolution no change");
var sequential = Preview("gira X 90 grados", turned);
Require(Vector3.Distance(Vector3.Transform(Vector3.UnitY, sequential.Rotation), Vector3.UnitZ) < 1e-5, "rotation about own axis");

Require(Preview("escala uniformemente por 1,2").Scale == original.Scale * 1.2f, "uniform factor");
Require(Preview("multiplica la escala X por 0.5").Scale == new Vector3(1,3,4), "axis factor");
Require(Preview("fija la escala Z a 1").Scale == new Vector3(2,3,1), "absolute scale axis");
Require(Preview("fija la escala todos los ejes a 2").Scale == new Vector3(2), "absolute uniform scale");
Require(original == new BonePose(new Vector3(1,2,3),Quaternion.Identity,new Vector3(2,3,4)), "original remains immutable");

Reject("");
Reject("mueve 2");
Reject("gira 5 grados");
Reject("escala x 0");
Reject("escala y -3");
Reject("mueve x 2 y z 4");
Reject("mueve x 2; escala y 1.2");
Reject("mueve x 1,2,3");
Reject("mueve x NaN");
Reject("mueve x 99999999999999999999999999999999999999999999999");
Reject("gira x 45", original with { Rotation = new Quaternion(0,0,0,0) });
Reject("escala x 2", original with { Scale = new Vector3(float.MaxValue,1,1) });
Require(Preview("mueve x 0") == original, "no-op");

Require(BoneCommands.TryPreviewSeries("mueve x 2; escala uniformemente por 2", original, out var compound, out _)
    && compound.Position.X == 3 && compound.Scale == original.Scale * 2, "compound commands");
Require(!BoneCommands.TryPreviewSeries("mueve x 2; texto inválido", original, out var rejected, out _)
    && rejected == original, "compound preview is atomic");

var points = new[] { new Vector3(0,0,1), new Vector3(1,0,1), new Vector3(0,1,1) };
var faces = new[] { 0,1,2 };
using var obj = new MemoryStream();
MeshExport.Obj(points,faces,obj);
string objText = Encoding.UTF8.GetString(obj.ToArray());
Require(objText.Contains("v 0 0 -1") && objText.Contains("f 1 3 2"), "OBJ coordinate conversion / winding");
using var gltf = new MemoryStream();
MeshExport.Gltf(points,faces,gltf);
gltf.Position=0;
using var document = JsonDocument.Parse(gltf);
var json = document.RootElement;
Require(json.GetProperty("asset").GetProperty("version").GetString()=="2.0", "glTF version");
var rawBuffer = json.GetProperty("buffers")[0];
Require(rawBuffer.GetProperty("byteLength").GetInt32()==48, "glTF buffer length");
byte[] binary = Convert.FromBase64String(rawBuffer.GetProperty("uri").GetString()!.Split(',')[1]);
Require(binary.Length==48 && BinaryPrimitives.ReadInt32LittleEndian(binary.AsSpan(40,4))==2, "glTF triangle winding");
Require(BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(binary.AsSpan(8,4)))==-1, "glTF right-handed coordinates");
try { MeshExport.Obj(points,new[]{0,1,3},new MemoryStream()); throw new Exception("Expected rejected index."); }
catch (InvalidDataException) { passed++; }
Console.WriteLine($"Editor: {passed} comprobaciones correctas.");


// Synthetic assets: no proprietary sample is needed to verify packaging.
string zipDir = Path.Combine(Path.GetTempPath(), "uabea-zip-test-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(zipDir);
try
{
    string zipPath = Path.Combine(zipDir, "all.zip");
    void Json(Stream s) => s.Write(Encoding.UTF8.GetBytes("{\"m_Name\":\"Prueba\",\"value\":7}"));
    void Raw(Stream s) => s.Write(new byte[] { 0, 42, 255 });
    void BadJson(Stream s) { s.WriteByte(123); throw new InvalidDataException("Synthetic unsupported type"); }
    void BadRaw(Stream s) { s.WriteByte(42); throw new EndOfStreamException("Synthetic truncated data"); }
    var assets = new[]
    {
        new ZipAsset(0, "test.assets", long.MinValue, 1, "GameObject", "../Prueba:1", Json, Raw),
        new ZipAsset(1, "test.assets", long.MinValue, 1, "GameObject", "../Prueba:1", Json, Raw),
        new ZipAsset(1, "test.assets", 10, 2, "Unknown", "fallback", BadJson, Raw),
        new ZipAsset(1, "test.assets", 11, 2, "Unknown", "failure", BadJson, BadRaw)
    };
    var result = BulkAssetZip.Export(zipPath, assets);
    Require(result == new ZipExportResult(2, 1, 1), "bulk counts");
    using (var archive = ZipFile.OpenRead(zipPath))
    {
        Require(archive.Entries.Count == 5, "no partial or missing entries");
        Require(archive.Entries.Select(e => e.FullName).Distinct().Count() == 5, "unique names across files");
        Require(archive.Entries.All(e => !e.FullName.Split('/').Any(p => p == "..") && !e.FullName.Contains(':')), "safe ZIP paths");
        using var manifestStream = archive.GetEntry("manifest.json")!.Open();
        using var manifest = JsonDocument.Parse(manifestStream);
        var items = manifest.RootElement.GetProperty("objects");
        Require(items.GetArrayLength() == 4, "every object in manifest");
        Require(items[0].GetProperty("pathId").GetString() == long.MinValue.ToString(), "lossless 64-bit PathID");
        Require(items[0].GetProperty("name").GetString() == "../Prueba:1", "original name preserved");
        using var jsonStream = archive.GetEntry(items[0].GetProperty("entry").GetString()!)!.Open();
        using var jsonAsset = JsonDocument.Parse(jsonStream);
        Require(jsonAsset.RootElement.GetProperty("value").GetInt32() == 7, "valid JSON object");
        using var rawStream = archive.GetEntry(items[2].GetProperty("entry").GetString()!)!.Open();
        using var raw = new MemoryStream();
        rawStream.CopyTo(raw);
        Require(raw.ToArray().SequenceEqual(new byte[] { 0, 42, 255 }), "exact binary fallback");
        Require(items[3].GetProperty("entry").ValueKind == JsonValueKind.Null, "failed has no entry");
        Require(items[3].GetProperty("rawError").GetString()!.Contains("truncated"), "error reported");
        Require(archive.GetEntry("errores.txt") != null, "error report exists");
    }
    var before = File.ReadAllBytes(zipPath);
    IEnumerable<ZipAsset> FailEnumeration()
    {
        yield return assets[0];
        throw new InvalidOperationException("Synthetic interrupted export");
    }
    try { BulkAssetZip.Export(zipPath, FailEnumeration()); throw new Exception("Expected failure"); }
    catch (InvalidOperationException) { }
    Require(File.ReadAllBytes(zipPath).SequenceEqual(before), "existing ZIP survives fatal export");
    Require(Directory.GetFiles(zipDir).Length == 1, "temporary files cleaned");
}
finally
{
    Directory.Delete(zipDir, true);
}
Console.WriteLine($"Editor y ZIP: {passed} comprobaciones correctas.");
