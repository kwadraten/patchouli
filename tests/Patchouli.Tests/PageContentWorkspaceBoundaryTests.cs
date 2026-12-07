using System.Reflection;
using System.Text.RegularExpressions;
using FluentAssertions;
using Patchouli.Core.Documents;
using Patchouli.Core.Ids;
using Patchouli.Core.Layout;
using Patchouli.Core.Results;
using Patchouli.Infrastructure.Documents;
using Patchouli.UI;
using Patchouli.UI.ViewModels;
using Patchouli.UseCases.Documents;

namespace Patchouli.Tests;

[Collection("RetainedTabUI")]
[Trait("Category", "ui")]
public sealed class PageContentWorkspaceBoundaryTests(AvaloniaSharedSessionFixture headless)
{
    [Theory]
    [InlineData("revision")]
    [InlineData("session")]
    [InlineData("library")]
    public async Task Manual_content_response_cannot_publish_after_newer_revision_ended_session_or_Library_switch(
        string superseded)
    {
        await headless.Session.Dispatch(async () =>
        {
            using TemporaryAppSettingsFile settings = new();
            await using MainWindowViewModel main = new(settingsPath: settings.Path);
            DocumentInstanceId document = DocumentInstanceId.New();
            PageId pageId = PageId.New();
            DocumentTreeRevisionId revision = DocumentTreeRevisionId.New();
            LibraryItemViewModel item = new(ItemId.New().ToString(), "manual", "book", "", "", "", null,
                document.ToString(), FileAssetId.New().ToString(), "source.pdf", "", 1, 0, "", _ => Task.CompletedTask,
                _ => Task.CompletedTask);
            using PdfWorkspaceViewModel workspace = new(main, item);
            Set(workspace, "_currentPageId", pageId);
            Set(workspace, "_currentRevisionId", revision);
            Set(workspace, "_loadedDocumentInstanceId", document);
            TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            System.Runtime.CompilerServices.StrongBox<bool> current = new(true);
            int currentChecks = 0;
            PageEditSessionId sessionId = PageEditSessionId.New();
            DocumentBox box = new(revision, DocumentBoxId.New(), document, pageId, null, null, "text", null,
                new NormalizedBBox(.1, .1, .5, .5), new TextBoxPayload("stale must never appear"), null, null, null,
                false);
            CompiledMarkdown compiled = new("stale must never appear", [], [],
                new MarkdigMarkdownEngine().Parse("stale must never appear"));
            IPageContentUseCases owner = DispatchProxy.Create<IPageContentUseCases, ManualPageProxy>();
            ((ManualPageProxy)(object)owner).Call = (method, args) => method.Name switch
            {
                nameof(IPageContentUseCases.ReadAsync) => Delayed(),
                nameof(IPageContentUseCases.IsCurrent) => IsCurrent(),
                nameof(IPageContentUseCases.IsSessionActive) => current.Value,
                _ => throw new InvalidOperationException("No Host, edit or native operation may be requested: " +
                                                         method.Name)
            };

            bool IsCurrent()
            {
                currentChecks++;
                return current.Value;
            }

            async Task<Result<PageContentSnapshot>> Delayed()
            {
                entered.TrySetResult();
                await release.Task;
                return Result<PageContentSnapshot>.Success(new PageContentSnapshot(new PageContentRead(document, pageId,
                    revision,
                    superseded == "session" ? sessionId : null), revision, 1, [box], compiled, []));
            }

            workspace.PageContentUseCasesHandler = () => Task.FromResult(owner);
            // Bind the capability to its original Library epoch before simulating an active edit.
            await (Task<IPageContentUseCases>)typeof(PdfWorkspaceViewModel).GetMethod("PageContentAsync",
                BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(workspace, null)!;
            if (superseded == "session")
            {
                Set(workspace, "_editContent", owner);
                Set(workspace, "_draftRevisionId", revision);
                typeof(PdfWorkspaceViewModel).GetProperty(nameof(PdfWorkspaceViewModel.EditSessionId))!.SetValue(
                    workspace, sessionId);
            }

            Task loading =
                (Task)typeof(PdfWorkspaceViewModel).GetMethod("LoadBoxesIntoViewAsync",
                        BindingFlags.NonPublic | BindingFlags.Instance)!
                    .Invoke(workspace, [revision, superseded == "session", null])!;
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (superseded == "library")
            {
                Set(main, "_libraryGeneration", main.LibraryGeneration + 1);
            }
            else
            {
                current.Value = false;
            }

            release.TrySetResult();
            await loading;
            workspace.BoundingBoxes.Should().BeEmpty();
            workspace.PreviewBlocks.Should().BeEmpty();
            workspace.OverlapMarkers.Should().BeEmpty();
            if (superseded != "library")
            {
                currentChecks.Should().BeGreaterThan(0);
            }

            main.HasOpenRuntimeDatabase.Should().BeFalse("manual content uses only its typed capability");
            // The proxy deliberately provides no teardown/commit/native operations; there was no backend edit.
            if (superseded == "session")
            {
                typeof(PdfWorkspaceViewModel).GetProperty(nameof(PdfWorkspaceViewModel.EditSessionId))!.SetValue(
                    workspace, null);
            }

            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public void Manual_workspace_members_never_reach_the_Host_service_graph()
    {
        string source = File.ReadAllText(TestPaths.FromRepositoryRoot("src", "Patchouli.UI", "ViewModels", "Ocr",
            "PdfWorkspaceViewModel.cs"));
        foreach (string method in new[]
                 {
                     "PersistDraftBoxAsync", "ConfirmSplitAsync", "AcceptLocalOcrAsync", "ConfirmMergeAsync",
                     "DeleteSelectedAsync", "MoveSiblingGroupAsync", "MoveBoxToAsync", "IndentSelectedAsync",
                     "OutdentSelectedAsync", "ReadManualSnapshotAsync", "LoadBoxesIntoViewAsync", "LoadPreviewAsync",
                     "CopyMarkdownAsync", "EnterEditModeAsync", "DraftEditsDifferFromStartAsync",
                     "CommitEditSessionAsync", "DiscardDraftAsync", "LoadPageRevisionsAsync", "RevertPageRevisionAsync",
                     "ChooseContinuationSourceAsync", "ClearContinuationAsync"
                 })
        {
            string body = Member(source, method);
            foreach (string forbidden in new[]
                     {
                         "ServicesAsync(", ".DocumentTrees.", ".DocumentTreeEditor.", ".DocumentMarkdown.", ".Overlaps."
                     })
            {
                body.Should().NotContain(forbidden, method + " belongs wholly to the manual page capability");
            }
        }
    }

    private static string Member(string source, string name)
    {
        Match match = Regex.Match(source,
            @"(?m)^    (?:private|internal|public) [^\r\n]*\b" + name + @"\(");
        match.Success.Should().BeTrue(name);
        int brace = source.IndexOf('{', match.Index), depth = 1, pos = brace + 1;
        while (depth > 0 && pos < source.Length)
        {
            if (source[pos] == '{')
            {
                depth++;
            }
            else if (source[pos] == '}')
            {
                depth--;
            }

            pos++;
        }

        return source[brace..pos];
    }

    private static void Set(object target, string field, object? value)
    {
        target.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);
    }

    public class ManualPageProxy : DispatchProxy
    {
        public Func<MethodInfo, object?[], object?> Call = null!;

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            return Call(method!, args!);
        }
    }
}
