using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace UABEAvalonia
{
    internal sealed record ZipAsset(
        int FileId, string Source, long PathId, int ClassId, string Type, string Name,
        Action<Stream> WriteJson, Action<Stream> WriteRaw);

    internal sealed record ZipExportResult(int Json, int Binary, int Failed);

    // Independent of the Unity reader and UI so the packaging and failure paths can be tested.
    internal static class BulkAssetZip
    {
        public static ZipExportResult Export(string destination, IEnumerable<ZipAsset> objects)
        {
            destination = Path.GetFullPath(destination);
            string temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            string staging = temporary + ".object";
            int json = 0, binary = 0, failed = 0, ordinal = 0;
            var results = new List<(ZipAsset Asset, string? Entry, string Status, string? JsonError, string? RawError)>();
            try
            {
                using (var output = new FileStream(temporary, FileMode.CreateNew))
                using (var zip = new ZipArchive(output, ZipArchiveMode.Create))
                using (var scratch = new FileStream(staging, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                    65536, FileOptions.DeleteOnClose))
                {
                    foreach (var asset in objects)
                    {
                        ++ordinal;
                        string stem = $"file_{asset.FileId.ToString(CultureInfo.InvariantCulture)}_{SafeName(Path.GetFileName(asset.Source))}/" +
                            $"{asset.ClassId.ToString(CultureInfo.InvariantCulture)}_{SafeName(asset.Type)}/" +
                            $"{SafeName(asset.Name)}_{asset.PathId.ToString(CultureInfo.InvariantCulture)}_{ordinal.ToString(CultureInfo.InvariantCulture)}";
                        string? jsonError = TryStage(scratch, asset.WriteJson);
                        if (jsonError == null)
                        {
                            string entry = "json/" + stem + ".json";
                            CopyToZip(zip, scratch, entry);
                            ++json;
                            results.Add((asset, entry, "json", null, null));
                            continue;
                        }

                        string? rawError = TryStage(scratch, asset.WriteRaw);
                        if (rawError == null)
                        {
                            string entry = "binary/" + stem + ".dat";
                            CopyToZip(zip, scratch, entry);
                            ++binary;
                            results.Add((asset, entry, "binary", jsonError, null));
                        }
                        else
                        {
                            ++failed;
                            results.Add((asset, null, "failed", jsonError, rawError));
                        }
                    }

                    using (var entry = zip.CreateEntry("manifest.json").Open())
                    using (var writer = new Utf8JsonWriter(entry, new JsonWriterOptions { Indented = true }))
                    {
                        writer.WriteStartObject();
                        writer.WriteNumber("total", ordinal);
                        writer.WriteNumber("json", json);
                        writer.WriteNumber("binary", binary);
                        writer.WriteNumber("failed", failed);
                        writer.WriteStartArray("objects");
                        foreach (var r in results)
                        {
                            writer.WriteStartObject();
                            writer.WriteNumber("fileId", r.Asset.FileId);
                            writer.WriteString("source", r.Asset.Source);
                            // String preserves all 64 bits even in JavaScript-based JSON editors.
                            writer.WriteString("pathId", r.Asset.PathId.ToString(CultureInfo.InvariantCulture));
                            writer.WriteNumber("classId", r.Asset.ClassId);
                            writer.WriteString("type", r.Asset.Type);
                            writer.WriteString("name", r.Asset.Name);
                            writer.WriteString("entry", r.Entry);
                            writer.WriteString("status", r.Status);
                            writer.WriteString("jsonError", r.JsonError);
                            writer.WriteString("rawError", r.RawError);
                            writer.WriteEndObject();
                        }
                        writer.WriteEndArray();
                        writer.WriteEndObject();
                    }

                    using (var entry = zip.CreateEntry("errores.txt").Open())
                    using (var writer = new StreamWriter(entry, new UTF8Encoding(false)))
                    {
                        writer.WriteLine($"Total: {ordinal}; JSON: {json}; binarios: {binary}; fallidos: {failed}");
                        foreach (var r in results)
                        {
                            if (r.JsonError == null) continue;
                            writer.WriteLine($"Archivo {r.Asset.FileId}, PathID {r.Asset.PathId}, {r.Asset.Name}: {r.JsonError}");
                            if (r.RawError != null) writer.WriteLine("  Binario: " + r.RawError);
                        }
                    }
                }
                // Publish only a fully closed archive. No partial ZIP replaces the destination.
                File.Move(temporary, destination, true);
                return new ZipExportResult(json, binary, failed);
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
                if (File.Exists(staging)) File.Delete(staging);
            }
        }

        private static string? TryStage(FileStream scratch, Action<Stream> write)
        {
            scratch.SetLength(0);
            scratch.Position = 0;
            try
            {
                write(scratch);
                scratch.Flush();
                return null;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return ex.GetType().Name + ": " + ex.Message;
            }
        }

        private static void CopyToZip(ZipArchive zip, Stream scratch, string name)
        {
            scratch.Position = 0;
            using var entry = zip.CreateEntry(name, CompressionLevel.Fastest).Open();
            scratch.CopyTo(entry);
        }

        private static string SafeName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "sin_nombre";
            var result = new StringBuilder();
            foreach (char c in name)
            {
                if (result.Length >= 72) break;
                result.Append(char.IsControl(c) || "<>:\"/\\|?*".Contains(c) ? '_' : c);
            }
            if (result.Length != 0 && char.IsHighSurrogate(result[result.Length - 1])) result.Length--;
            string safe = result.ToString().Trim(' ', '.');
            return safe.Length == 0 ? "sin_nombre" : safe;
        }
    }
}
