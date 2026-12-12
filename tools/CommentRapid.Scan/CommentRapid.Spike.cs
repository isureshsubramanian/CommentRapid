namespace CommentRapid.VisualStudio;

/// <summary>Exercises the XML documentation display in the CommentRapid popup.</summary>
internal static class SpikeSample
{
    // ## Try the comment popup
    // Expand this region, then click the glyph to preview **bold** and `inline code`.
    // Set the line comment action to **Copy** or **Move** to try it in the scan preview.
    internal const string Marker = "// String literals remain visible.";

    /* This standalone block comment provides a second region for the outline experiment.
       Its marker should remain on the opening line while the block is collapsed. */
    internal const string SecondMarker = "Block comment sample";
}
