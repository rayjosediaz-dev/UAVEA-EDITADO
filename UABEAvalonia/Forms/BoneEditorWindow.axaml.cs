using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Media;
using Avalonia.Threading;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using UABEAvalonia.BoneEditor;

namespace UABEAvalonia
{
    public partial class BoneEditorWindow : Window
    {
        private BoneWorkspace? editor;
        private BoneEntry? selected;
        private BoneEditSnapshot? snapshot;
        private BonePose? pending;
        private readonly List<(BoneEntry Entry, BoneEditSnapshot Before, BonePose Next)> group = new();
        private List<BoneEntry> SelectedBones() => boneList.SelectedItems?.OfType<BoneEntry>().ToList() ??
            (selected == null ? new List<BoneEntry>() : new List<BoneEntry> { selected });
        private IReadOnlyList<BoneEntry> bones = Array.Empty<BoneEntry>();

        public BoneEditorWindow()
        {
            InitializeComponent();
            searchBox.TextChanged += (_, _) => Filter();
            boneList.SelectionChanged += (_, _) => SelectBone();
            instructionBox.TextChanged += (_, _) => ClearPreview();
            previewButton.Click += (_, _) => Preview(false);
            restoreButton.Click += (_, _) => Preview(true);
            discardButton.Click += (_, _) => ClearPreview();
            applyButton.Click += (_, _) => Apply();
            closeButton.Click += (_, _) => Close();
            rescanButton.Click += (_, _) => Scan();
            skeletonButton.Click += async (_, _) =>
            {
                if (editor == null || bones.Count == 0) return;
                var proposed = group.ToDictionary(e => e.Entry, e => e.Next);
                var picked = await new SkeletonStudioWindow(editor, bones, proposed, selected).ShowDialog<BoneEntry?>(this);
                if (picked != null)
                {
                    searchBox.Text = "";
                    boneList.SelectedItems?.Clear();
                    boneList.SelectedItem = picked;
                    SelectBone();
                }
            };
            undoButton.Click += (_, _) => History(true);
            redoButton.Click += (_, _) => History(false);
            SetEnabled(false);
        }

        public BoneEditorWindow(BoneWorkspace editor, bool fromBundle) : this()
        {
            this.editor = editor;
            saveHint.Text = fromBundle
                ? "Para guardar: vuelve a Recursos, elige Archivo → Guardar, cierra esa ventana y guarda el bundle desde Archivo → Guardar como."
                : "Para guardar una copia: vuelve a Recursos y elige Archivo → Guardar como.";
            Opened += (_, _) => Dispatcher.UIThread.Post(Scan, DispatcherPriority.Background);
        }

        private void Scan()
        {
            if (editor == null)
                return;
            try
            {
                ClearPreview();
                var scan = editor.Scan();
                bones = scan.Bones;
                scanStatus.Text = $"{scan.Bones.Count} huesos · {scan.Renderers} mallas esqueléticas.";
                if (scan.UnresolvedReferences != 0 || scan.UnsupportedRenderers != 0)
                    scanStatus.Text += $"\n{scan.UnresolvedReferences} referencias omitidas, " +
                        $"{scan.UnsupportedRenderers} mallas no compatibles.";
                if (scan.Bones.Count == 0)
                    scanStatus.Text += "\nNo se encontraron Transform válidos referenciados por m_Bones en los archivos cargados.";
                Filter();
            }
            catch (Exception ex)
            {
                bones = Array.Empty<BoneEntry>();
                Filter();
                scanStatus.Text = "No se pudo detectar los huesos: " + ex.Message;
            }
        }

        private void Filter()
        {
            var keep = selected;
            string query = (searchBox.Text ?? "").Trim();
            var filtered = bones.Where(b => b.ToString().Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
            boneList.ItemsSource = filtered;
            boneList.SelectedItem = keep != null && filtered.Contains(keep) ? keep : filtered.FirstOrDefault();
            SelectBone();
        }

        private void SelectBone()
        {
            selected = boneList.SelectedItems?.OfType<BoneEntry>().FirstOrDefault() ?? boneList.SelectedItem as BoneEntry;
            group.Clear();
            batchPreview.IsVisible = false;
            groupLabel.Text = $"{SelectedBones().Count} huesos seleccionados. La tabla muestra el primero.";
            snapshot = null;
            pending = null;
            SetEnabled(false);

            if (selected == null || editor == null)
            {
                selectedName.Text = "Selecciona un hueso";
                selectedId.Text = "";
                originalPosition.Text = originalRotation.Text = originalScale.Text = "—";
                currentPosition.Text = currentRotation.Text = currentScale.Text = "—";
                SetProposed(null);
                editStatus.Text = "Selecciona un recurso de la lista.";
                return;
            }

            selectedName.Text = selected.Name;
            selectedId.Text = $"{selected.File.name}  ·  Path ID {selected.PathId}";
            try
            {
                var baseline = editor.Original(selected);
                snapshot = editor.ReadSnapshot(selected);
                originalPosition.Text = Format(baseline.Position);
                originalRotation.Text = Format(baseline.Rotation);
                originalScale.Text = Format(baseline.Scale);
                ShowCurrent(snapshot.Pose);
                SetProposed(null);
                SetEnabled(true);
                editStatus.Text = "Escribe una instrucción o prepara la restauración.";
            }
            catch (Exception ex)
            {
                originalPosition.Text = originalRotation.Text = originalScale.Text = "—";
                currentPosition.Text = currentRotation.Text = currentScale.Text = "—";
                SetProposed(null);
                editStatus.Text = "No se puede leer este hueso: " + ex.Message;
            }
        }

        private void SetEnabled(bool available)
        {
            instructionBox.IsEnabled = available;
            previewButton.IsEnabled = available;
            restoreButton.IsEnabled = available;
            discardButton.IsEnabled = available && pending.HasValue;
            applyButton.IsEnabled = available && group.Any(e => e.Before.Pose != e.Next);
            skeletonButton.IsEnabled = editor != null && bones.Count > 0;
            undoButton.IsEnabled = editor?.History.CanUndo == true;
            redoButton.IsEnabled = editor?.History.CanRedo == true;
        }

        private void ShowCurrent(BonePose pose)
        {
            currentPosition.Text = Format(pose.Position);
            currentRotation.Text = Format(pose.Rotation);
            currentScale.Text = Format(pose.Scale);
        }

        private void SetProposed(BonePose? pose)
        {
            proposedPosition.Text = pose.HasValue ? Format(pose.Value.Position) : "—";
            proposedRotation.Text = pose.HasValue ? Format(pose.Value.Rotation) : "—";
            proposedScale.Text = pose.HasValue ? Format(pose.Value.Scale) : "—";

            proposedPosition.FontWeight = pose.HasValue && snapshot != null && pose.Value.Position != snapshot.Pose.Position
                ? Avalonia.Media.FontWeight.Bold : Avalonia.Media.FontWeight.Normal;
            proposedRotation.FontWeight = pose.HasValue && snapshot != null && pose.Value.Rotation != snapshot.Pose.Rotation
                ? Avalonia.Media.FontWeight.Bold : Avalonia.Media.FontWeight.Normal;
            proposedScale.FontWeight = pose.HasValue && snapshot != null && pose.Value.Scale != snapshot.Pose.Scale
                ? Avalonia.Media.FontWeight.Bold : Avalonia.Media.FontWeight.Normal;
            DrawPoses(snapshot?.Pose, pose);

        }

        private void ClearPreview()
        {
            bool hadPreview = group.Count > 0 || pending.HasValue;
            group.Clear();
            batchPreview.IsVisible = false;
            pending = null;
            SetProposed(null);
            SetEnabled(snapshot != null);
            if (hadPreview)
                editStatus.Text = "Vista previa descartada. No se aplicaron cambios.";
        }

        private void Preview(bool restore)
        {
            ClearPreview();
            if (selected == null || editor == null)
                return;
            try
            {
                string message = restore ? "Restauración de los valores originales." : "";
                var planned = new List<(BoneEntry Entry, BoneEditSnapshot Before, BonePose Next)>();
                var targets = SelectedBones();
                if (targets.Count > 500) throw new InvalidOperationException("Selecciona como máximo 500 huesos por operación.");
                foreach (var entry in targets)
                {
                    var before = editor.ReadSnapshot(entry);
                    BonePose next;
                    if (restore) next = editor.Original(entry);
                    else if (!BoneCommands.TryPreviewSeries(instructionBox.Text, before.Pose, out next, out message))
                    {
                        editStatus.Text = message;
                        return;
                    }
                    planned.Add((entry, before, next));
                }
                if (planned.Count == 0) return;
                group.AddRange(planned);
                var first = planned[0];
                snapshot = first.Before;
                pending = first.Next;
                ShowCurrent(snapshot.Pose);
                SetProposed(pending);
                batchPreview.IsVisible = planned.Count > 1;
                batchPreview.Text = string.Join("\n\n", planned.Select(e =>
                    $"{e.Entry}\nP: {Short(e.Before.Pose.Position)} → {Short(e.Next.Position)}\nR: {Short(e.Before.Pose.Rotation)} → {Short(e.Next.Rotation)}\nS: {Short(e.Before.Pose.Scale)} → {Short(e.Next.Scale)}"));
                SetEnabled(true);
                editStatus.Text = $"{message} {planned.Count} huesos previsualizados; {planned.Count(e => e.Before.Pose != e.Next)} modificarían sus valores.";
            }
            catch (Exception ex)
            {
                snapshot = null;
                ClearPreview();
                editStatus.Text = "No se pudo preparar la vista previa: " + ex.Message;
            }
        }

        private void Apply()
        {
            if (editor == null || group.Count == 0)
                return;

            try
            {
                int changed = editor.ApplyBatch(group, "Edición de huesos");
                SelectBone();
                editStatus.Text = changed > 0
                    ? $"{changed} huesos modificados. Aún debes guardar el archivo."
                    : "No había cambios que aplicar.";
            }
            catch (Exception ex)
            {
                SelectBone();
                editStatus.Text = "No se pudo aplicar: " + ex.Message;
            }
        }

        private void History(bool back)
        {
            if (editor == null) return;
            try
            {
                string message = back ? editor.History.Undo() : editor.History.Redo();
                SelectBone();
                editStatus.Text = message + " · " + editor.History.Description;
            }
            catch (Exception ex) { editStatus.Text = ex.Message; }
        }
        private static string Short(Vector3 v) => $"({F(v.X)}, {F(v.Y)}, {F(v.Z)})";
        private static string Short(Quaternion q) => $"({F(q.X)}, {F(q.Y)}, {F(q.Z)}, {F(q.W)})";

        // Isometric diagram of the selected local transform, not a model renderer.
        private static Point Project(double x, double y, double z) =>
            new(0.85 * x - 0.65 * z, -0.9 * y + 0.3 * x + 0.35 * z);

        private static Point[] ProjectPose(BonePose pose)
        {
            var q = pose.Rotation;
            float length = q.LengthSquared();
            if (length < 1e-12f || !float.IsFinite(length))
                return Array.Empty<Point>();
            q = Quaternion.Normalize(q);
            var p = pose.Position;
            Point origin = Project(p.X, p.Y, p.Z);

            Point End(Vector3 direction, float scale)
            {
                var v = Vector3.Transform(direction, q);
                return Project(p.X + (double)v.X * scale, p.Y + (double)v.Y * scale, p.Z + (double)v.Z * scale);
            }

            return new[] { origin, End(Vector3.UnitX, pose.Scale.X),
                End(Vector3.UnitY, pose.Scale.Y), End(Vector3.UnitZ, pose.Scale.Z) };
        }

        private void DrawPoses(BonePose? actual, BonePose? proposal)
        {
            poseCanvas.Children.Clear();
            if (!actual.HasValue)
            {
                AddDiagramLabel("Selecciona un hueso para visualizar sus ejes.", 20, 66);
                return;
            }
            var a = ProjectPose(actual.Value);
            var b = proposal.HasValue ? ProjectPose(proposal.Value) : Array.Empty<Point>();
            double extent = 1;
            foreach (var point in a.Concat(b))
                extent = Math.Max(extent, Math.Max(Math.Abs(point.X), Math.Abs(point.Y)));
            double factor = 58 / extent;

            DrawPanel(a, 120, factor, "Actual");
            DrawPanel(b, 360, factor, "Propuesto");
            if (!proposal.HasValue)
                AddDiagramLabel("Sin vista previa", 305, 78);
        }

        private void DrawPanel(Point[] points, double centerX, double factor, string title)
        {
            AddDiagramLabel(title, centerX - 35, 5);
            if (points.Length != 4)
                return;

            Point center = new(centerX, 90);
            Point Place(Point p) => new(center.X + p.X * factor, center.Y + p.Y * factor);
            var joint = Place(points[0]);
            AddDiagramLine(center, joint, new SolidColorBrush(Color.Parse("#8993A0")), 1);
            AddDiagramLine(joint, Place(points[1]), new SolidColorBrush(Color.Parse("#DE5353")), 3);
            AddDiagramLine(joint, Place(points[2]), new SolidColorBrush(Color.Parse("#28A66A")), 3);
            AddDiagramLine(joint, Place(points[3]), new SolidColorBrush(Color.Parse("#397CE6")), 3);
            var marker = new Ellipse { Width = 7, Height = 7,
                Fill = new SolidColorBrush(Color.Parse("#8993A0")) };
            Canvas.SetLeft(marker, joint.X - 3.5);
            Canvas.SetTop(marker, joint.Y - 3.5);
            poseCanvas.Children.Add(marker);
        }

        private void AddDiagramLine(Point start, Point end, IBrush brush, double thickness)
        {
            poseCanvas.Children.Add(new Line { StartPoint = start, EndPoint = end,
                Stroke = brush, StrokeThickness = thickness });
        }

        private void AddDiagramLabel(string text, double x, double y)
        {
            var label = new TextBlock { Text = text, FontSize = 12 };
            Canvas.SetLeft(label, x);
            Canvas.SetTop(label, y);
            poseCanvas.Children.Add(label);
        }

        private static string F(float value) => value.ToString("G9", CultureInfo.InvariantCulture);
        private static string Format(Vector3 v) => $"X {F(v.X)}\nY {F(v.Y)}\nZ {F(v.Z)}";
        private static string Format(Quaternion q) => $"X {F(q.X)}\nY {F(q.Y)}\nZ {F(q.Z)}\nW {F(q.W)}";
    }
}
