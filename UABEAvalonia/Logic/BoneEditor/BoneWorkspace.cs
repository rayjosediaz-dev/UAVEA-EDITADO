using AssetsTools.NET;
using AssetsTools.NET.Extra;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using UABEAvalonia.Studio;

namespace UABEAvalonia.BoneEditor
{
    public sealed record BoneEntry(AssetsFileInstance File, long PathId, string Name)
    {
        public override string ToString() => $"{Name}  |  {File.name}  |  ID {PathId}";
    }

    public sealed record SkeletonJoint(BoneEntry Entry, BoneEntry? Parent, Vector3 Position);

    public sealed record BoneScan(IReadOnlyList<BoneEntry> Bones, int Renderers,
        int UnresolvedReferences, int UnsupportedRenderers);

    public sealed record BoneEditSnapshot(BonePose Pose, byte[] SerializedBytes);

    /// <summary>
    /// Only Transform assets actually referenced by SkinnedMeshRenderer.m_Bones
    /// are included. All writes use UABEA's existing asset replacer pipeline.
    /// </summary>
    public sealed class BoneWorkspace
    {
        private readonly AssetWorkspace workspace;
        private readonly Dictionary<(string File, long Path), BonePose> originals = new();

        public ResourceHistory History { get; }
        public BoneWorkspace(AssetWorkspace workspace, ResourceHistory? history = null)
        {
            this.workspace = workspace;
            History = history ?? new ResourceHistory(workspace);
        }

        public BoneScan Scan()
        {
            var found = new Dictionary<(string, long), BoneEntry>();
            var renderers = workspace.GetAssetsOfType(AssetClassID.SkinnedMeshRenderer);
            int unresolved = 0, unsupported = 0;

            foreach (var renderer in renderers)
            {
                try
                {
                    var field = ReadField(renderer);
                    var boneArray = field["m_Bones"]["Array"];
                    if (boneArray.IsDummy)
                    {
                        unsupported++;
                        continue;
                    }
                    foreach (var pointer in boneArray.Children)
                    {
                        try
                        {
                            var transform = Resolve(renderer.FileInstance, pointer);
                            if (transform == null || transform.ClassId != (int)AssetClassID.Transform ||
                                !CanEdit(transform.FileInstance))
                            {
                                unresolved++;
                                continue;
                            }

                            var key = Key(transform.FileInstance, transform.PathId);
                            if (found.ContainsKey(key))
                                continue;

                            var transformField = ReadField(transform);
                            string name = $"Transform {transform.PathId}";
                            var gameObject = Resolve(transform.FileInstance, transformField["m_GameObject"]);
                            if (gameObject != null && gameObject.ClassId == (int)AssetClassID.GameObject)
                            {
                                try
                                {
                                    var nameField = ReadField(gameObject)["m_Name"];
                                    if (!nameField.IsDummy && !string.IsNullOrWhiteSpace(nameField.AsString))
                                        name = nameField.AsString;
                                }
                                catch { /* Stable ID is sufficient when the name cannot be read. */ }
                            }
                            var entry = new BoneEntry(transform.FileInstance, transform.PathId, name);
                            // Establish the restore baseline only for safely readable transforms.
                            var snapshot = ReadSnapshot(entry);
                            originals.TryAdd(key, snapshot.Pose);
                            found.Add(key, entry);
                        }
                        catch { unresolved++; }
                    }
                }
                catch { unsupported++; }
            }

            return new BoneScan(found.Values.OrderBy(b => b.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(b => b.File.name).ThenBy(b => b.PathId).ToList(),
                renderers.Count, unresolved, unsupported);
        }

        private bool CanEdit(AssetsFileInstance file) =>
            !workspace.fromBundle ||
            (workspace.LoadedFiles.Count > 0 && workspace.LoadedFiles[0].parentBundle != null &&
             ReferenceEquals(file.parentBundle, workspace.LoadedFiles[0].parentBundle));

        private static (string, long) Key(AssetsFileInstance file, long pathId) => (file.path, pathId);

        public BonePose Original(BoneEntry entry) => originals[Key(entry.File, entry.PathId)];

        private AssetContainer? Resolve(AssetsFileInstance file, AssetTypeValueField pointer)
        {
            if (pointer.IsDummy || pointer["m_FileID"].IsDummy || pointer["m_PathID"].IsDummy)
                return null;
            int fileId = pointer["m_FileID"].AsInt;
            long pathId = pointer["m_PathID"].AsLong;
            if (fileId < 0 || pathId == 0)
                return null;
            return workspace.GetAssetContainer(file, fileId, pathId);
        }

        private AssetTypeValueField ReadField(AssetContainer container)
        {
            // Create a fresh value field; never mutate a cached value during preview.
            var reader = container.FileReader ?? throw new InvalidDataException("No hay lector del recurso.");
            var template = workspace.GetTemplateField(container);
            return template.MakeValue(reader, container.FilePosition);
        }

        private static float ReadFloat(AssetTypeValueField parent, string name)
        {
            var f = parent[name];
            if (f.IsDummy || f.Value == null || f.Value.ValueType != AssetValueType.Float)
                throw new InvalidDataException($"El campo {name} no es un float compatible.");
            return f.AsFloat;
        }

        private static Vector3 ReadVector(AssetTypeValueField field) =>
            new(ReadFloat(field, "x"), ReadFloat(field, "y"), ReadFloat(field, "z"));

        private static BonePose ReadPose(AssetTypeValueField field)
        {
            var rot = field["m_LocalRotation"];
            var pose = new BonePose(ReadVector(field["m_LocalPosition"]),
                new Quaternion(ReadFloat(rot, "x"), ReadFloat(rot, "y"), ReadFloat(rot, "z"), ReadFloat(rot, "w")),
                ReadVector(field["m_LocalScale"]));
            if (!pose.IsFinite)
                throw new InvalidDataException("La transformación contiene valores no finitos.");
            return pose;
        }

        private AssetContainer GetTransform(BoneEntry entry)
        {
            var container = workspace.GetAssetContainer(entry.File, 0, entry.PathId);
            if (container == null || container.ClassId != (int)AssetClassID.Transform || !CanEdit(container.FileInstance))
                throw new InvalidDataException("El hueso ya no está disponible.");
            return container;
        }

        // Refuse unknown layouts, truncated data, big-endian files and round-trip
        // mismatches rather than risking unrelated fields in the serialized asset.
        private (AssetTypeValueField Field, BoneEditSnapshot Snapshot) ReadValidated(AssetContainer container)
        {
            var reader = container.FileReader ?? throw new InvalidDataException("No hay lector.");
            if (container.FileInstance.file.Reader.BigEndian || reader.BigEndian)
                throw new NotSupportedException("Este editor no modifica transformaciones big-endian.");
            if (container.Size == 0 || container.Size > 1024 * 1024)
                throw new InvalidDataException("Tamaño de Transform no compatible.");

            var field = ReadField(container);
            var pose = ReadPose(field);
            var raw = new byte[(int)container.Size];
            Stream stream = reader.BaseStream;
            long previousPosition = stream.Position;
            try
            {
                stream.Position = container.FilePosition;
                stream.ReadExactly(raw);
            }
            finally { stream.Position = previousPosition; }

            byte[] roundtrip = field.WriteToByteArray(false);
            if (!roundtrip.AsSpan().SequenceEqual(raw))
                throw new InvalidDataException("No se puede reproducir exactamente el Transform original.");
            return (field, new BoneEditSnapshot(pose, raw));
        }

        public BoneEditSnapshot ReadSnapshot(BoneEntry entry) => ReadValidated(GetTransform(entry)).Snapshot;

        public bool Apply(BoneEntry entry, BoneEditSnapshot expected, BonePose next)
        {
            var change = Prepare(entry, expected, next);
            if (change == null) return false;
            History.Apply("Editar hueso " + entry.Name, new[] { change });
            return true;
        }

        public int ApplyBatch(IEnumerable<(BoneEntry Entry, BoneEditSnapshot Before, BonePose Next)> edits, string description)
        {
            var changes = edits.Select(e => Prepare(e.Entry, e.Before, e.Next)).OfType<ResourceChange>().ToList();
            History.Apply(description, changes);
            return changes.Count;
        }

        private ResourceChange? Prepare(BoneEntry entry, BoneEditSnapshot expected, BonePose next)
        {
            if (!next.IsFinite)
                throw new InvalidDataException("Los valores modificados no son finitos.");
            var container = GetTransform(entry);
            var (field, snapshot) = ReadValidated(container);
            if (!snapshot.SerializedBytes.AsSpan().SequenceEqual(expected.SerializedBytes))
                throw new InvalidOperationException("El recurso cambió desde la vista previa; vuelve a previsualizar.");
            if (snapshot.Pose == next)
                return null;

            if (snapshot.Pose.Position != next.Position)
                WriteVector(field["m_LocalPosition"], next.Position);
            if (snapshot.Pose.Rotation != next.Rotation)
            {
                var rotation = field["m_LocalRotation"];
                rotation["x"].AsFloat = next.Rotation.X;
                rotation["y"].AsFloat = next.Rotation.Y;
                rotation["z"].AsFloat = next.Rotation.Z;
                rotation["w"].AsFloat = next.Rotation.W;
            }
            if (snapshot.Pose.Scale != next.Scale)
                WriteVector(field["m_LocalScale"], next.Scale);

            byte[] data = field.WriteToByteArray(false);
            if (data.Length != snapshot.SerializedBytes.Length)
                throw new InvalidDataException("El tamaño de Transform cambiaría. No se guardaron cambios.");

            return new ResourceChange(container.FileInstance, container.PathId, container.ClassId,
                snapshot.SerializedBytes, data);
        }

        public IReadOnlyList<SkeletonJoint> BuildSkeleton(IReadOnlyList<BoneEntry> entries,
            IReadOnlyDictionary<BoneEntry, BonePose>? proposed = null)
        {
            var byId = entries.ToDictionary(e => Key(e.File, e.PathId));
            var overrides = proposed?.ToDictionary(e => Key(e.Key.File, e.Key.PathId), e => e.Value)
                ?? new Dictionary<(string, long), BonePose>();
            var matrices = new Dictionary<(string, long), Matrix4x4>();
            var active = new HashSet<(string, long)>();
            Matrix4x4 World(AssetContainer c, int depth)
            {
                var key = Key(c.FileInstance, c.PathId);
                if (matrices.TryGetValue(key, out var cached)) return cached;
                if (depth > 128 || !active.Add(key))
                    throw new InvalidDataException("Jerarquía circular o demasiado profunda.");
                try
                {
                    var field = ReadField(c);
                    var p = overrides.TryGetValue(key, out var edit) ? edit : ReadPose(field);
                    if (p.Rotation.LengthSquared() < 1e-12f || !float.IsFinite(p.Rotation.LengthSquared()))
                        throw new InvalidDataException("Rotación no válida.");
                    Matrix4x4 m = Matrix4x4.CreateScale(p.Scale) *
                        Matrix4x4.CreateFromQuaternion(Quaternion.Normalize(p.Rotation)) *
                        Matrix4x4.CreateTranslation(p.Position);
                    var pointer = field["m_Father"];
                    var father = Resolve(c.FileInstance, pointer);
                    if (!pointer.IsDummy && !pointer["m_PathID"].IsDummy && pointer["m_PathID"].AsLong != 0)
                    {
                        if (father == null || father.ClassId != (int)AssetClassID.Transform)
                            throw new InvalidDataException("Padre no disponible.");
                        m *= World(father, depth + 1);
                    }
                    matrices.Add(key, m);
                    return m;
                }
                finally { active.Remove(key); }
            }
            var result = new List<SkeletonJoint>();
            foreach (var entry in entries)
            {
                try
                {
                    var c = GetTransform(entry);
                    var m = World(c, 0);
                    var position = Vector3.Transform(Vector3.Zero, m);
                    if (!float.IsFinite(position.X) || !float.IsFinite(position.Y) || !float.IsFinite(position.Z) ||
                        Math.Max(Math.Abs(position.X),Math.Max(Math.Abs(position.Y),Math.Abs(position.Z))) > 1e12f) continue;
                    var parent = Resolve(c.FileInstance, ReadField(c)["m_Father"]);
                    BoneEntry? parentEntry = null;
                    if (parent != null) byId.TryGetValue(Key(parent.FileInstance, parent.PathId), out parentEntry);
                    result.Add(new SkeletonJoint(entry, parentEntry, position));
                }
                catch { /* Unsupported or corrupt branch remains omitted in the viewer. */ }
            }
            return result;
        }

        private static void WriteVector(AssetTypeValueField field, Vector3 value)
        {
            field["x"].AsFloat = value.X;
            field["y"].AsFloat = value.Y;
            field["z"].AsFloat = value.Z;
        }
    }
}
