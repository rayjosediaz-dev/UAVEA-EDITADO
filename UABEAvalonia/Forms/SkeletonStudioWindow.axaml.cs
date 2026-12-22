using System;
using System.Collections.Generic;
using Avalonia.Controls;
using UABEAvalonia.BoneEditor;

namespace UABEAvalonia
{
    public partial class SkeletonStudioWindow : Window
    {
        private IReadOnlyList<SkeletonJoint> actual = Array.Empty<SkeletonJoint>();
        private IReadOnlyList<SkeletonJoint> preview = Array.Empty<SkeletonJoint>();
        private BoneEntry? selected;
        public SkeletonStudioWindow()
        {
            InitializeComponent();
            currentBtn.Click += (_, _) => skeletonView.SetSkeleton(actual, selected);
            proposedBtn.Click += (_, _) => skeletonView.SetSkeleton(preview, selected);
            centerBtn.Click += (_, _) => skeletonView.ResetView();
            skeletonView.JointSelected += joint => { selected = joint; jointLabel.Text = joint.ToString(); selectBtn.IsEnabled = true; };
            selectBtn.Click += (_, _) => Close(selected);
            cancelBtn.Click += (_, _) => Close(null);
        }
        public SkeletonStudioWindow(BoneWorkspace workspace, IReadOnlyList<BoneEntry> entries,
            IReadOnlyDictionary<BoneEntry, BonePose> pending, BoneEntry? selection) : this()
        {
            selected = selection;
            actual = workspace.BuildSkeleton(entries);
            preview = pending.Count == 0 ? actual : workspace.BuildSkeleton(entries, pending);
            proposedBtn.IsEnabled = pending.Count > 0;
            selectBtn.IsEnabled = selected != null;
            skeletonView.SetSkeleton(actual, selected);
            skeletonInfo.Text = $"{actual.Count} de {entries.Count} huesos visibles. Arrastra para girar, rueda para ampliar. Las propuestas modifican el esqueleto, no deforman la malla.";
            if (selected != null) jointLabel.Text = selected.ToString();
        }
    }
}
