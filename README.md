<div align="center">

<img src="src/CommentRapid.VisualStudio/Resources/CommentRapid-icon.png" width="96" height="96" alt="CommentRapid icon">

# CommentRapid

**Keep C# comments within reach without crowding the editor.**

Visual Studio 2022 17.14 and Visual Studio 2026 · Windows x64 and Arm64

[Marketplace](https://marketplace.visualstudio.com/items?itemName=SureshSubramanian.CommentRapid) · [Releases](https://github.com/isureshsubramanian/CommentRapid/releases) · [Getting started](#getting-started) · [Configuration](#configuration) · [Build and test](#build-and-test) · [Report an issue](https://github.com/isureshsubramanian/CommentRapid/issues)

</div>

CommentRapid collapses matching C# comments as you work and puts a clickable icon beside them. When you want a saved note, scan the current file, project, or solution to copy or move matching comments into JSON sidecars. Open a saved note from the editor margin to preview Markdown, edit the text, or delete the note.

## Choose how to handle comments

| Action | Result |
| --- | --- |
| **Collapse** | Hides matching comments with Visual Studio outlining and keeps the source unchanged. Click the margin icon to read the comment. |
| **Copy to notes** | Saves a note linked to the code and leaves the original comment in the file. |
| **Move to notes** | Saves a recovery note before removing the comment. You review the matches and confirm the source edits first. |
| **Restore notes to source** | Reinstates moved comments when the source still matches the saved move. CommentRapid saves the restored source before removing its recovery notes. |

Each comment style can have its own action. The defaults collapse standalone `//`, `/* */`, and `///` comments of at least 20 characters directly above a declaration. Common tool directives, copyright notices, generated files, and test paths are excluded by the default rules.

## Getting started

1. Install from the [Visual Studio Marketplace](https://marketplace.visualstudio.com/items?itemName=SureshSubramanian.CommentRapid). To install manually instead, download a VSIX from [GitHub Releases](https://github.com/isureshsubramanian/CommentRapid/releases) or [build it locally](#build-and-test). Close Visual Studio, open the VSIX, and select the instance to install it into.
2. Open a C# file and click the comment icon in the editor margin to view a matching comment.
3. To save notes, open **Tools → Options → CommentRapid → Configuration** and set a comment style to **Copy to notes** or **Move to notes**.
4. Choose **Tools → CommentRapid → Scan Solution for Comments**, select a scope, and run the scan. Double-click a result to open its source line. Choose **Copy notes** or **Move to notes** when the preview contains matches for that action.

Use **Tools → CommentRapid → Restore Notes to Source** to review and restore moved notes. Restore saves the affected files, including any unsaved changes already in those editor buffers.

## Configuration

Set your personal defaults under **Tools → Options → CommentRapid → Configuration**. To share rules with a team, add `commentnotes.config.json` beside the solution. A file of the same name beside a project can override individual settings. Precedence is **project → solution → Visual Studio defaults**.

This example copies line comments while leaving XML documentation visible.

```json
{
  "schemaVersion": 1,
  "notesFolder": ".comment-notes",
  "scan": {
    "minLength": 20,
    "placement": "aboveDeclaration",
    "styles": {
      "line": { "action": "copy" },
      "xmlDoc": { "include": false }
    }
  }
}
```

Rules also support regular-expression filters, excluded paths, and project filters. Use `"placement": "anywhere"` to include eligible trailing comments. Block comments between code tokens stay in the source. Return focus to the C# editor after saving settings to refresh live collapse.

## Saved notes and source edits

- **Storage.** Notes are saved as JSON files under `.comment-notes` by default. The folder mirrors the solution-relative source paths. Choose a different folder inside the solution with `notesFolder`, and track it in source control if the notes should travel with the code.
- **Review.** A scan shows matching comments and rule exclusions before Apply. Move and Restore check Git status, flag files with local changes or unavailable status, and ask for confirmation.
- **Verification.** CommentRapid checks C# tokens and preprocessor content before editing. An edit in an open editor uses a single source undo step. Restore retains recovery notes if it cannot verify the saved source.
- **XML documentation.** Moving `///` comments removes them from IntelliSense and can affect builds that require documentation on public APIs. The XML documentation action can be configured independently.

Files linked to multiple projects are skipped. If project context is unavailable, the scan can use Solution Explorer files. Source edits in that mode require an open C# file that parses without preprocessor directives or syntax errors.

## Build and test

Build on Windows with the .NET 10 SDK and the .NET Framework 4.7.2 targeting pack.

```powershell
dotnet build CommentRapid.slnx -c Release
dotnet run --project tools/CommentRapid.Scan -c Release
```

The Release package is emitted to `src/CommentRapid.VisualStudio/bin/Release/net472/CommentRapid.VisualStudio.vsix`. With the Visual Studio extension development workload installed, build and run the Debug project with F5 to start an experimental instance.

Use [the sample C# file](tools/CommentRapid.Scan/CommentRapid.Spike.cs) to try live collapse and Markdown preview. Use a disposable copy to try Move and Restore. The scanner tool exercises extraction, configuration, anchoring, storage, source-change planning, and the Git check. Pass a source folder after `--` to run a read-only timing pass.

## GitHub Actions and releases

GitHub Actions runs the scanner checks and builds a Windows VSIX. The package is available as the `CommentRapid-vsix` artifact on each successful build. Push a tag matching the VSIX manifest version, such as `v0.4.1`, to publish a GitHub prerelease with the versioned VSIX after both jobs pass.

For dependency terms, see [Third-party notices](THIRD-PARTY-NOTICES.md). For another Visual Studio extension by the same author, see [DiffRapid](https://marketplace.visualstudio.com/items?itemName=SureshSubramanian.DiffRapid).

## From the maker of Agni

[Agni](https://github.com/isureshsubramanian/Agni) is a programming language for .NET that catches bugs your tests can
miss. It is new, and feedback is welcome.
