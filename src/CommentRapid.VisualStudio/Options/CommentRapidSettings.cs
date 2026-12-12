using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Utilities.UnifiedSettings;

namespace CommentRapid.VisualStudio;

internal static class CommentRapidSettings
{
    private const string Prefix = "commentRapid.configuration.";

    internal static async Task<CommentConfigurationDefaults> ReadAsync(IAsyncServiceProvider services)
    {
        CommentConfigurationDefaults defaults = CommentConfigurationDefaults.BuiltIn;
        try
        {
            var manager = await services.GetServiceAsync(typeof(SVsUnifiedSettingsManager)).ConfigureAwait(false) as ISettingsManager;
            if (manager?.GetReader() is not { } reader)
                return defaults;

            int minimumLength = Read(reader, "minimumLength", defaults.MinimumLength);
            bool aboveDeclaration = Read(reader, "placement", string.Empty) switch
            {
                "aboveDeclaration" => true,
                "anywhere" => false,
                _ => defaults.AboveDeclaration
            };
            return new CommentConfigurationDefaults(
                minimumLength is >= 0 and <= 100_000 ? minimumLength : defaults.MinimumLength,
                aboveDeclaration,
                Read(reader, "excludeCommentedOutCode", defaults.ExcludeCommentedOutCode),
                Read(reader, "includeLine", defaults.Line.Include),
                ReadAction(reader, "lineAction", defaults.Line.Action),
                Read(reader, "includeBlock", defaults.Block.Include),
                ReadAction(reader, "blockAction", defaults.Block.Action),
                Read(reader, "includeXmlDoc", defaults.XmlDoc.Include),
                ReadAction(reader, "xmlDocAction", defaults.XmlDoc.Action));
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or NotSupportedException)
        {
            return defaults;
        }
    }

    private static T Read<T>(ISettingsReader reader, string name, T fallback) where T : notnull
    {
        var result = reader.GetValue<T>(Prefix + name, SettingReadOptions.RequireValidation);
        return result.Outcome == SettingRetrievalOutcome.Success && result.Value is not null ? result.Value : fallback;
    }

    private static CommentAction ReadAction(ISettingsReader reader, string name, CommentAction fallback) => Read(reader, name, string.Empty) switch
    {
        "collapse" => CommentAction.Collapse,
        "copy" => CommentAction.Copy,
        "move" => CommentAction.Move,
        _ => fallback
    };

    // Visual Studio identifies this service by GUID. Its marker is internal to the IDE.
    [Guid("e3684f31-344e-42ea-9047-b620fdc7ac25")]
    private interface SVsUnifiedSettingsManager { }
}
