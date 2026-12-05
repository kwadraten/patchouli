using System.Text.Json;
using Avalonia.Headless;
using FluentAssertions;
using Patchouli.Core.Bibliography;
using Patchouli.Core.Results;
using Patchouli.Host.Composition;
using Patchouli.UI.ViewModels;
using Patchouli.UI.ViewModels.Editor;
using Patchouli.UseCases.ItemWrite;

namespace Patchouli.Tests;

[Collection("Avalonia")]
public sealed class ItemEditorUseCaseTests
{
    [Fact]
    public Task Successful_save_uses_the_loaded_version_and_refreshes_it_for_the_next_save()
    {
        return WithEditorAsync(async (editor, writer, services, original) =>
        {
            editor.Title = "《修改后的题录》\U0001F642\n第二行";
            editor.HasUnsavedChanges.Should().BeTrue();

            await editor.SaveCommand.ExecuteAsync();

            LibraryItemWriteRequest first = writer.Requests.Should().ContainSingle().Subject;
            first.ItemId.Should().Be(original.ItemId);
            first.ExpectedUpdatedAt.Should().Be(original.UpdatedAt);
            using JsonDocument payload = JsonDocument.Parse(first.Yaml);
            payload.RootElement.GetProperty("csl").GetProperty("title").GetString().Should().Be(editor.Title);
            ItemMetadata afterFirst = (await services.Items.GetItemAsync(original.ItemId)).Value;
            afterFirst.Title.Should().Be(editor.Title);
            editor.Status.Should().StartWith("题录已保存");
            editor.HasUnsavedChanges.Should().BeFalse();
            editor.IsSaving.Should().BeFalse();

            editor.Title = "第二次保存";
            await editor.SaveCommand.ExecuteAsync();

            writer.Requests.Should().HaveCount(2);
            writer.Requests[1].ExpectedUpdatedAt.Should().Be(afterFirst.UpdatedAt);
            (await services.Items.GetItemAsync(original.ItemId)).Value.Title.Should().Be("第二次保存");
            editor.HasUnsavedChanges.Should().BeFalse();
        });
    }

    [Theory]
    [InlineData(AppErrorCodes.Conflict, "题录已被其他操作修改，请重新加载后再保存")]
    [InlineData(AppErrorCodes.DatabaseError, "题录保存失败")]
    public Task Write_failure_displays_the_error_and_preserves_unsaved_edits(string code, string expectedStatus)
    {
        return WithEditorAsync(async (editor, writer, services, original) =>
        {
            const string message = "Fake write failure";
            writer.Write = (_, _) => Task.FromResult(Result<LibraryItemWriteResult>.Failure(code, message));
            editor.Title = "待保存标题";

            await editor.SaveCommand.ExecuteAsync();

            writer.Requests.Should().ContainSingle().Which.ExpectedUpdatedAt.Should().Be(original.UpdatedAt);
            editor.Status.Should().Contain(expectedStatus).And.Contain(message);
            editor.Title.Should().Be("待保存标题");
            editor.HasUnsavedChanges.Should().BeTrue();
            editor.IsSaving.Should().BeFalse();
            (await services.Items.GetItemAsync(original.ItemId)).Value.Title.Should().Be(original.Title);
        });
    }

    [Fact]
    public Task Edits_made_during_the_write_stay_dirty_after_it_commits()
    {
        return WithEditorAsync(async (editor, writer, services, original) =>
        {
            TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Func<LibraryItemWriteRequest, CancellationToken, Task<Result<LibraryItemWriteResult>>> write = writer.Write;
            writer.Write = async (request, token) =>
            {
                started.SetResult();
                await resume.Task;
                return await write(request, token);
            };
            editor.Title = "已提交草稿";
            Task saving = editor.SaveCommand.ExecuteAsync();
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            try
            {
                editor.IsSaving.Should().BeTrue();
                editor.Title = "保存期间的更改";
            }
            finally
            {
                resume.SetResult();
                await saving;
            }

            editor.IsSaving.Should().BeFalse();
            editor.HasUnsavedChanges.Should().BeTrue();
            editor.Title.Should().Be("保存期间的更改");
            (await services.Items.GetItemAsync(original.ItemId)).Value.Title.Should().Be("已提交草稿");
        });
    }

    [Fact]
    public Task Cancellation_reaches_the_write_and_clears_the_saving_state()
    {
        return WithEditorAsync(async (editor, writer, _, _) =>
        {
            using CancellationTokenSource cancellation = new();
            CancellationToken expectedToken = cancellation.Token;
            Action cancel = cancellation.Cancel;
            writer.Write = (_, token) =>
            {
                token.Should().Be(expectedToken);
                cancel();
                return Task.FromCanceled<Result<LibraryItemWriteResult>>(token);
            };
            editor.Title = "已取消的草稿";

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                editor.SaveCommand.ExecuteAsync(expectedToken));

            writer.Requests.Should().ContainSingle();
            editor.HasUnsavedChanges.Should().BeTrue();
            editor.IsSaving.Should().BeFalse();
        });
    }

    [Fact]
    public Task Invalid_title_never_reaches_the_write()
    {
        return WithEditorAsync(async (editor, writer, _, _) =>
        {
            editor.Title = " ";

            await editor.SaveCommand.ExecuteAsync();

            writer.Requests.Should().BeEmpty();
            editor.Status.Should().Be("标题不能为空。");
            editor.HasUnsavedChanges.Should().BeTrue();
            editor.IsSaving.Should().BeFalse();
        });
    }

    private static async Task WithEditorAsync(Func<ItemEditorViewModel, RecordingItemWriter, HostServices, ItemMetadata,
        Task> exercise)
    {
        using HeadlessUnitTestSession session = HeadlessUnitTestSession.StartNew(typeof(HeadlessTestApp));
        await session.Dispatch<int>(async () =>
        {
            using TemporaryAppSettingsFile settings = new();
            await using TemporarySqliteDatabase database = TemporarySqliteDatabase.Create();
            await using MainWindowViewModel main = new(settingsPath: settings.Path)
                { RuntimeDatabasePath = database.Path };
            await main.OpenDatabaseCommand.ExecuteAsync();
            await main.Library.CreateCommand.ExecuteAsync();
            HostServices services = await main.ServicesAsync();
            Result<ItemMetadata> created = await services.Items.CreateItemAsync(new CreateItemRequest("book", "原题录"));
            created.IsSuccess.Should().BeTrue(created.ErrorMessage);
            RecordingItemWriter writer = new((await main.UseCasesAsync()).ItemWrite);
            await using ItemEditorViewModel editor = new(main, null, null, writer);
            await editor.LoadAsync(created.Value.ItemId.ToString());
            await exercise(editor, writer, services, created.Value);
            return 0;
        }, CancellationToken.None);
    }

    private sealed class RecordingItemWriter(ILibraryItemWriteUseCases inner) : ILibraryItemWriteUseCases
    {
        public List<LibraryItemWriteRequest> Requests { get; } = [];

        public Func<LibraryItemWriteRequest, CancellationToken, Task<Result<LibraryItemWriteResult>>> Write
        {
            get;
            set;
        } =
            inner.WriteAsync;

        public Task<Result<LibraryItemWriteResult>> WriteAsync(LibraryItemWriteRequest request,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Write(request, cancellationToken);
        }
    }
}
