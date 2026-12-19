using System.ComponentModel;
using System.Windows.Controls;
using AudioQualityChecker.Services;

namespace AudioQualityChecker;

public partial class MainWindow
{
    private bool _mwLoading;
    private string _mwLastLoadError = "";

    private void InitializeMwReliability()
    {
        Closing += (_, e) =>
        {
            if (_mwSaving) { e.Cancel = true; MwStatusText.Text = "Wait for the current metadata save to finish."; }
            else if (!MwConfirmDiscard()) e.Cancel = true;
        };
        foreach (var row in _mwFields)
        {
            row.Left.TextChanged += (_, _) => MwShowUnsaved(false);
            row.Right.TextChanged += (_, _) => MwShowUnsaved(true);
        }
    }

    private void MwShowUnsaved(bool right)
    {
        if (_mwVisible && !_mwLoading && !_mwSaving && MwHasUnsavedEdits(right))
            MwStatusText.Text = right ? "Unsaved edits on the right. Click Save right to write them."
                : "Unsaved edits on the left. Click Save left to write them.";
    }

    private void MwLoadAllValues(bool right, TagLib.Tag tag)
    {
        MetadataEnrichmentField[] fields =
        {
            MetadataEnrichmentField.Title, MetadataEnrichmentField.Artist, MetadataEnrichmentField.Album,
            MetadataEnrichmentField.AlbumArtist, MetadataEnrichmentField.Year, MetadataEnrichmentField.TrackNumber,
            MetadataEnrichmentField.DiscNumber, MetadataEnrichmentField.Genre, MetadataEnrichmentField.Composer,
            MetadataEnrichmentField.Comment
        };
        for (int i = 0; i < fields.Length; i++)
            (right ? _mwFields[i].Right : _mwFields[i].Left).Text = MetadataTransferService.TagValue(tag, fields[i]);
    }

    private void MwRememberSide(bool right)
    {
        foreach (var row in _mwFields)
            if (right) row.RightSaved = row.Right.Text;
            else row.LeftSaved = row.Left.Text;
    }

    private void MwSetSideEnabled(bool right, bool enabled)
    {
        foreach (var row in _mwFields) (right ? row.Right : row.Left).IsEnabled = enabled;
        foreach (var arrow in MwButtons(MwFieldsGrid)) arrow.IsEnabled = _mwLeft != null && _mwRight != null;
        foreach (var button in MwButtons(MetadataWorkspacePanel))
            if (Equals(button.Content, right ? "Save right" : "Save left")) button.IsEnabled = enabled;
    }

    private static IEnumerable<Button> MwButtons(System.Windows.DependencyObject parent)
    {
        foreach (object child in System.Windows.LogicalTreeHelper.GetChildren(parent))
            if (child is System.Windows.DependencyObject dependency)
            {
                if (dependency is Button button) yield return button;
                foreach (var nested in MwButtons(dependency)) yield return nested;
            }
    }

    private bool MwHasUnsavedEdits(bool right) => (right ? _mwRight : _mwLeft) != null
        && ((right ? _mwRightCoverDirty : _mwLeftCoverDirty)
            || _mwFields.Any(row => (right ? row.Right.Text : row.Left.Text) != (right ? row.RightSaved : row.LeftSaved)));

    private bool MwConfirmDiscard(bool? right = null)
    {
        if (!_mwVisible || !(right.HasValue ? MwHasUnsavedEdits(right.Value)
                : MwHasUnsavedEdits(false) || MwHasUnsavedEdits(true))) return true;
        return ErrorDialog.Confirm("Discard Metadata Edits",
            "There are unsaved metadata edits. Discard them and continue?", this,
            confirmLabel: "Discard", cancelLabel: "Keep editing", severity: AlertSeverity.Warning);
    }
}
