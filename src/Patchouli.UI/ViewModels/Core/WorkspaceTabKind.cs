using System.ComponentModel;
using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows.Input;
using Avalonia.Media;
using Dapper;
using Patchouli.Core.Credentials;
using Patchouli.Core.Documents;
using Patchouli.Core.Files;
using Patchouli.Core.Ids;
using Patchouli.Core.Import;
using Patchouli.Core.Layout;
using Patchouli.Core.Results;
using Patchouli.Infrastructure.Snapshots;
using Patchouli.Infrastructure.Workflows;
using Patchouli.Mcp;
using Patchouli.McpServer;
using Patchouli.Ocr;
using Patchouli.Core.Search;

namespace Patchouli.UI.ViewModels;

public enum WorkspaceTabKind
{
    Library,
    PdfWorkspace,
    Settings,
    SyncCenter,
    SearchResults,
    OcrQueue,
    ItemEditor = 7,

    // Value 8 belonged to the retired standalone CSL manager, and value 6 to the retired chat tab.
    About = 9,
    Changelog,
    Agent = 11,
    PluginView = 12,
    ExtensionManager,
    RemoteLibrary
}
