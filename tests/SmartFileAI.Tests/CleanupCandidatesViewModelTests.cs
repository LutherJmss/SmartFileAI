using System.Collections.Specialized;
using Microsoft.Extensions.DependencyInjection;
using SmartFileAI.Core.Interfaces;
using SmartFileAI.Core.Models.Cleanup;
using SmartFileAI.Core.Models.Entities;
using SmartFileAI.Core.Models;
using SmartFileAI.Core.Models.Enums;
using SmartFileAI.Database;
using SmartFileAI.FileOperations;
using SmartFileAI.FileOperations.Cleanup;
using SmartFileAI.FileOperations.Cleanup.AI;
using SmartFileAI.FileOperations.Quarantine;
using SmartFileAI.UI.Services;
using SmartFileAI.UI.ViewModels;
using Xunit;

namespace SmartFileAI.Tests;

public sealed class CleanupCandidatesViewModelTests
{
    [Fact]
    public async Task EmptyScope_DoesNotStart_AndInvalidScopeIsRejected()
    {
        var reader = new FakeReader(); var vm = Create(reader);
        Assert.False(vm.StartAnalysisCommand.CanExecute(null));
        await vm.StartAnalysisAsync();
        Assert.Equal(0, reader.Calls);
        Assert.False(vm.IsRunning);
        Assert.Throws<ArgumentException>(() => vm.InitializeScope("relative"));
    }

    [Theory]
    [InlineData(JunkRiskLevel.Safe, CleanupRecommendation.Recommended, true)]
    [InlineData(JunkRiskLevel.Safe, CleanupRecommendation.NotRecommended, false)]
    [InlineData(JunkRiskLevel.Review, CleanupRecommendation.NeedsReview, false)]
    [InlineData(JunkRiskLevel.Protected, CleanupRecommendation.NotRecommended, false)]
    public void RowSelection_EnforcesSafeAndRecommendedOnly(JunkRiskLevel risk, CleanupRecommendation action, bool eligible)
    {
        var candidate = Candidate(Item(1), risk, action, 17);
        if (risk == JunkRiskLevel.Review) candidate.IsSelected = true; // Foundation permits explicit Review selection; this UI must not.
        var row = new CleanupCandidateRowViewModel(candidate);
        Assert.Equal(eligible, row.IsEligibleForSelection);
        Assert.Equal(eligible, row.IsSelected);
        row.IsSelected = false;
        Assert.False(candidate.IsSelected);
        row.IsSelected = true;
        Assert.Equal(eligible, row.IsSelected);
        Assert.Equal(eligible, candidate.IsSelected);
    }

    [Fact]
    public async Task CountsAndSelectionBytes_UseReclaimableBytesRatherThanIndexSize()
    {
        var reader = new FakeReader { Items = new[] { Item(1), Item(2), Item(3), Item(4) } };
        var analyzer = new FakeAnalyzer((item, _) => item.Id switch
        {
            1 => Candidate(item, JunkRiskLevel.Safe, CleanupRecommendation.Recommended, 7),
            2 => Candidate(item, JunkRiskLevel.Safe, CleanupRecommendation.Recommended, 13),
            3 => Candidate(item, JunkRiskLevel.Review, CleanupRecommendation.NeedsReview, 101),
            _ => Candidate(item, JunkRiskLevel.Protected, CleanupRecommendation.NotRecommended, 999)
        });
        var vm = Create(reader, analyzer); vm.InitializeScope(@"D:\Docs");
        await vm.StartAnalysisAsync();
        Assert.Equal(4, vm.AnalyzedCount); Assert.Equal(4, vm.CandidateCount);
        Assert.Equal(2, vm.SafeCount); Assert.Equal(1, vm.ReviewCount); Assert.Equal(1, vm.ProtectedCount);
        Assert.Equal(2, vm.SelectedCount); Assert.Equal(20m, vm.SelectedEstimatedBytes);
        vm.Candidates[0].IsSelected = false;
        vm.Candidates[2].IsSelected = true; vm.Candidates[3].IsSelected = true;
        Assert.Equal(1, vm.SelectedCount); Assert.Equal(13m, vm.SelectedEstimatedBytes);
        Assert.False(vm.IsPartial); Assert.False(vm.IsRunning);
    }

    [Fact]
    public async Task RiskAndKeywordFilters_ChangeVisibleCountButKeepAnalysisTotalsStable()
    {
        var reader = new FakeReader { Items = new[] { Item(1), Item(2), Item(3), Item(4) } };
        var analyzer = new FakeAnalyzer((item, _) => item.Id switch
        {
            1 => new CleanupCandidate(item, JunkCategory.TemporaryFile, JunkRiskLevel.Safe,
                CleanupRecommendation.Recommended, "alpha reason", new[] { "safe" }, 11),
            2 => new CleanupCandidate(item, JunkCategory.TemporaryFile, JunkRiskLevel.Review,
                CleanupRecommendation.NeedsReview, "beta reason", new[] { "review" }, 12),
            3 => new CleanupCandidate(item, JunkCategory.TemporaryFile, JunkRiskLevel.Protected,
                CleanupRecommendation.NotRecommended, "gamma reason", new[] { "protected" }, 13),
            _ => new CleanupCandidate(item, JunkCategory.TemporaryFile, JunkRiskLevel.Safe,
                CleanupRecommendation.Recommended, "beta safe", new[] { "safe" }, 14)
        });
        var vm = Create(reader, analyzer);
        vm.InitializeScope(@"D:\Docs");
        await vm.StartAnalysisAsync();
        Assert.Equal(4, vm.AnalyzedCount);
        Assert.Equal(4, vm.CandidateCount);
        Assert.Equal(2, vm.SafeCount);
        Assert.Equal(1, vm.ReviewCount);
        Assert.Equal(1, vm.ProtectedCount);
        Assert.Equal(4, vm.FilteredCount);
        Assert.False(vm.HasCandidatesButNoFilterMatches);

        vm.SelectedRiskFilter = CleanupRiskFilter.Safe;
        Assert.Equal(2, vm.FilteredCount);
        vm.CandidateFilterText = "missing";
        Assert.Empty(vm.FilteredCandidates);
        Assert.Equal(0, vm.FilteredCount);
        Assert.True(vm.HasCandidatesButNoFilterMatches);
        vm.CandidateFilterText = "beta";
        Assert.False(vm.HasCandidatesButNoFilterMatches);
        Assert.Single(vm.FilteredCandidates.Cast<CleanupCandidateRowViewModel>());
        Assert.Equal("beta safe", Assert.Single(vm.FilteredCandidates.Cast<CleanupCandidateRowViewModel>()).Reason);
        Assert.Equal(4, vm.CandidateCount);
        Assert.Equal(2, vm.SafeCount);
        Assert.Equal(1, vm.ReviewCount);
        Assert.Equal(1, vm.ProtectedCount);
    }

    [Fact]
    public async Task FilteringOutSelectedCandidate_ClearsSelectionDetailsAndInvalidatesPendingExplanation()
    {
        var analyzer = new GatedExplanationAnalyzer();
        var vm = Create(new FakeReader { Items = new[] { Item(1), Item(2) } }, aiAnalyzer: analyzer);
        vm.InitializeScope(@"D:\Docs");
        await vm.StartAnalysisAsync();
        var row1 = vm.Candidates.Single(row => row.Candidate.Item.Id == 1);
        vm.SelectedCandidate = row1;

        Task explanation = vm.ExplainSelectedAsync();
        await analyzer.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        vm.CandidateFilterText = "item2";
        Assert.Null(vm.SelectedCandidate);
        Assert.Empty(vm.ExplanationText);
        Assert.Empty(vm.ExplanationWarnings);

        analyzer.FirstResult.TrySetResult(new CleanupAIResult(new CleanupAIRequest(row1.Candidate),
            AIConfidenceLevel.High, "hidden candidate explanation", new[] { "hidden warning" }));
        await explanation.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(vm.ExplanationText);
        Assert.DoesNotContain("hidden warning", vm.ExplanationWarnings);
        Assert.Single(vm.FilteredCandidates);
    }

    [Fact]
    public async Task BulkSelection_OnlySelectsVisibleSafeOrdinaryFilesAndClearAllClearsAllEligibleRows()
    {
        var ordinary1 = Item(1);
        var review = Item(2);
        var directory = new FileItem { Id = 3, Name = "folder", FullPath = @"D:\Docs\folder", IsDirectory = true, Size = 30 };
        var ordinary4 = Item(4);
        var reader = new FakeReader { Items = new[] { ordinary1, review, directory, ordinary4 } };
        var analyzer = new FakeAnalyzer((item, _) => item.Id switch
        {
            1 => Candidate(item, JunkRiskLevel.Safe, CleanupRecommendation.Recommended, 10),
            2 => Candidate(item, JunkRiskLevel.Review, CleanupRecommendation.NeedsReview, 20),
            3 => Candidate(item, JunkRiskLevel.Safe, CleanupRecommendation.Recommended, 30),
            _ => Candidate(item, JunkRiskLevel.Safe, CleanupRecommendation.Recommended, 40)
        });
        var vm = Create(reader, analyzer);
        vm.InitializeScope(@"D:\Docs");
        await vm.StartAnalysisAsync();
        Assert.Equal(2, vm.SelectedCount); // only ordinary Safe rows are pre-selected
        vm.Candidates.Single(row => row.Candidate.Item.Id == 4).IsSelected = false;
        Assert.Equal(1, vm.SelectedCount);
        vm.SelectedRiskFilter = CleanupRiskFilter.Safe;
        vm.CandidateFilterText = "item1";
        vm.SelectSafeVisibleCommand.Execute(null);
        Assert.Equal(1, vm.SelectedCount); // selecting visible item 1 does not include filtered-out item 4

        vm.CandidateFilterText = "";
        vm.SelectSafeVisibleCommand.Execute(null);
        Assert.Equal(2, vm.SelectedCount); // adds ordinary Safe item 4; never Review or directory
        Assert.Equal(new long[] { 1, 4 }, vm.Candidates.Where(row => row.IsSelected).Select(row => row.Candidate.Item.Id));

        vm.CandidateFilterText = "missing";
        vm.ClearSelectionCommand.Execute(null);
        Assert.Equal(0, vm.SelectedCount); // clear is global, not limited by current filter
        Assert.Equal(0m, vm.SelectedEstimatedBytes);
    }

    [Fact]
    public async Task BusyAnalysisDisablesFilterAndBulkSelectionCommands()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reader = new FakeReader { Items = new[] { Item(1) }, OnRead = async (_, _) =>
        {
            entered.TrySetResult();
            await release.Task;
        }};
        var vm = Create(reader);
        vm.InitializeScope(@"D:\Docs");
        Task run = vm.StartAnalysisAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(vm.CanChangeFilters);
        Assert.False(vm.SelectSafeVisibleCommand.CanExecute(null));
        Assert.False(vm.ClearSelectionCommand.CanExecute(null));
        var originalRiskFilter = vm.SelectedRiskFilter;
        vm.SelectedRiskFilter = CleanupRiskFilter.Protected;
        Assert.Equal(originalRiskFilter, vm.SelectedRiskFilter);
        var originalText = vm.CandidateFilterText;
        vm.CandidateFilterText = "blocked";
        Assert.Equal(originalText, vm.CandidateFilterText);
        release.TrySetResult();
        await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(vm.CanChangeFilters);
    }

    [Fact]
    public async Task BusyStateChanges_NotifyCanChangeSelection()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var vm = Create(new FakeReader
        {
            Items = new[] { Item(1) },
            OnRead = async (_, _) =>
            {
                entered.TrySetResult();
                await release.Task;
            }
        });
        var notified = new List<string?>();
        vm.PropertyChanged += (_, args) => notified.Add(args.PropertyName);
        vm.InitializeScope(@"D:\Docs");
        Task run = vm.StartAnalysisAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains(nameof(vm.CanChangeSelection), notified);
        Assert.False(vm.CanChangeSelection);

        release.TrySetResult();
        await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(vm.CanChangeSelection);
        Assert.True(notified.Count(name => name == nameof(vm.CanChangeSelection)) >= 2);
    }

    [Fact]
    public async Task BusyQuarantine_NotifiesCanChangeSelectionAndRejectsInteraction()
    {
        var item = Item(1);
        var candidate = Candidate(item, JunkRiskLevel.Safe, CleanupRecommendation.Recommended, 4,
            new AnalyzedObjectIdentity(1, "00000000000000000000000000000001"));
        var batch = new GatedBatchQuarantine();
        var vm = Create(new FakeReader { Items = new[] { item } },
            new FakeAnalyzer((_, _) => candidate), batchQuarantine: batch);
        var notified = new List<string?>();
        vm.PropertyChanged += (_, args) => notified.Add(args.PropertyName);
        vm.InitializeScope(@"D:\Docs");
        await vm.StartAnalysisAsync();

        Task quarantine = vm.QuarantineSelectedCommand.ExecuteAsync(null);
        await batch.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(vm.CanChangeSelection);
        Assert.Contains(nameof(vm.CanChangeSelection), notified);
        batch.Release.TrySetResult();
        await quarantine.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(vm.CanChangeSelection);
        Assert.True(notified.Count(name => name == nameof(vm.CanChangeSelection)) >= 2);
    }

    [Fact]
    public async Task MockExplanation_IsDisplayedWithoutChangingCandidateClassificationOrSelection()
    {
        var item = Item(1);
        var candidate = Candidate(item, JunkRiskLevel.Safe, CleanupRecommendation.Recommended, 7);
        var vm = Create(new FakeReader { Items = new[] { item } }, new FakeAnalyzer((_, _) => candidate), aiAnalyzer: new MockAICleanupAnalyzer());
        vm.InitializeScope(@"D:\Docs");
        await vm.StartAnalysisAsync();
        var row = Assert.Single(vm.Candidates);
        var before = (candidate.RiskLevel, candidate.RecommendedAction, row.IsSelected);
        vm.SelectedCandidate = row;

        await vm.ExplainSelectedAsync();

        Assert.Equal(before.RiskLevel, candidate.RiskLevel);
        Assert.Equal(before.RecommendedAction, candidate.RecommendedAction);
        Assert.Equal(before.IsSelected, row.IsSelected);
        Assert.Equal(AIConfidenceLevel.Low, vm.ExplanationConfidence);
        Assert.Contains(candidate.Reason, vm.ExplanationText);
        Assert.Contains(vm.ExplanationWarnings, warning => warning.Contains("本地模拟", StringComparison.Ordinal));
        Assert.Contains(vm.ExplanationWarnings, warning => warning.Contains("不授予删除权限", StringComparison.Ordinal));
        Assert.Equal(2, vm.ExplanationWarnings.Count); // Mock warnings already cover both boundaries; no duplicate is appended.
        Assert.True(vm.CanExplainSelected); // Explanation is complete and remains explicitly requestable.
    }

    [Fact]
    public async Task StaleExplanation_CannotWriteToNewSelectedCandidate()
    {
        var item1 = Item(1);
        var item2 = Item(2);
        var analyzer = new GatedExplanationAnalyzer();
        var vm = Create(new FakeReader { Items = new[] { item1, item2 } }, aiAnalyzer: analyzer);
        vm.InitializeScope(@"D:\Docs");
        await vm.StartAnalysisAsync();
        var row1 = vm.Candidates.Single(row => row.Candidate.Item.Id == 1);
        var row2 = vm.Candidates.Single(row => row.Candidate.Item.Id == 2);
        vm.SelectedCandidate = row1;
        Task oldRequest = vm.ExplainSelectedAsync();
        await analyzer.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        vm.SelectedCandidate = row2;
        analyzer.FirstResult.TrySetResult(new CleanupAIResult(new CleanupAIRequest(row1.Candidate), AIConfidenceLevel.High,
            "old explanation", new[] { "old warning" }));
        await oldRequest.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Empty(vm.ExplanationText);
        Assert.DoesNotContain("old warning", vm.ExplanationWarnings);
        Assert.Equal("选择候选后点击“生成只读解释”。", vm.ExplanationStatus);

        await vm.ExplainSelectedAsync();
        Assert.Contains("candidate 2", vm.ExplanationText);
        Assert.Contains("candidate-2 warning", vm.ExplanationWarnings);
        Assert.Contains(vm.ExplanationWarnings, warning => warning.Contains("未调用外部 AI 模型或网络服务", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Reanalysis_InvalidatesLateExplanationFromPreviousRun()
    {
        var reader = new FakeReader { Items = new[] { Item(1) } };
        var analyzer = new GatedExplanationAnalyzer();
        var vm = Create(reader, aiAnalyzer: analyzer);
        vm.InitializeScope(@"D:\Docs");
        await vm.StartAnalysisAsync();
        vm.SelectedCandidate = Assert.Single(vm.Candidates);

        Task oldRequest = vm.ExplainSelectedAsync();
        await analyzer.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        reader.Items = new[] { Item(2) };
        await vm.StartAnalysisAsync();

        analyzer.FirstResult.TrySetResult(new CleanupAIResult(
            new CleanupAIRequest(new CleanupCandidate(Item(1), JunkCategory.TemporaryFile,
                JunkRiskLevel.Safe, CleanupRecommendation.Recommended, "old", new[] { "old" }, 1)),
            AIConfidenceLevel.High, "stale after reanalysis", new[] { "stale warning" }));
        await oldRequest.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Empty(vm.ExplanationText);
        Assert.DoesNotContain("stale warning", vm.ExplanationWarnings);
        var current = Assert.Single(vm.Candidates);
        Assert.Equal(2, current.Candidate.Item.Id);
        vm.SelectedCandidate = current;
        await vm.ExplainSelectedAsync();
        Assert.Contains("candidate 2", vm.ExplanationText);
    }

    [Fact]
    public async Task PreviewAndQuarantine_UseTheSameVisibleEligibleFileTargets()
    {
        var first = Item(1);
        var second = Item(2);
        var review = Item(3);
        var directory = new FileItem { Id = 4, Name = "folder", FullPath = @"D:\Docs\folder", IsDirectory = true };
        var reader = new FakeReader { Items = new[] { first, second, review, directory } };
        var analyzer = new FakeAnalyzer((item, _) => item.Id switch
        {
            3 => Candidate(item, JunkRiskLevel.Review, CleanupRecommendation.NeedsReview, 30),
            4 => Candidate(item, JunkRiskLevel.Protected, CleanupRecommendation.NotRecommended, 40),
            _ => Candidate(item, JunkRiskLevel.Safe, CleanupRecommendation.Recommended, item.Id * 10,
                new AnalyzedObjectIdentity(1, item.Id.ToString("X32")))
        });
        var confirmation = new RecordingBatchConfirmation();
        var batch = new RecordingBatchQuarantine();
        var vm = Create(reader, analyzer, batchQuarantine: batch, batchConfirmation: confirmation);
        vm.InitializeScope(@"D:\Docs");
        await vm.StartAnalysisAsync();
        vm.ClearSelection();
        vm.SelectedRiskFilter = CleanupRiskFilter.Safe;
        vm.CandidateFilterText = "item2";
        vm.SelectSafeVisibleCommand.Execute(null);

        await vm.QuarantineSelectedCommand.ExecuteAsync(null);

        Assert.Equal(new long[] { 2 }, confirmation.CandidateIds);
        Assert.Equal(20m, confirmation.EstimatedBytes);
        Assert.Equal(new[] { second.FullPath }, batch.Targets.Select(target => target.FullPath));
        Assert.Equal(new[] { new FileObjectIdentity(1, 2.ToString("X32")) },
            batch.Targets.Select(target => target.ExpectedIdentity));
        Assert.Equal(3, vm.CandidateCount);
        Assert.Equal(1, vm.SafeCount);
        Assert.Equal(1, vm.ReviewCount);
        Assert.Equal(1, vm.ProtectedCount);
        Assert.Equal(4, vm.AnalyzedCount);
        vm.SelectedRiskFilter = CleanupRiskFilter.All;
        vm.CandidateFilterText = string.Empty;
        Assert.Equal(vm.CandidateCount, vm.FilteredCount);
        Assert.Equal(0, vm.SelectedCount);
        Assert.Equal(0m, vm.SelectedEstimatedBytes);
        Assert.False(vm.QuarantineSelectedCommand.CanExecute(null));
    }

    [Fact]
    public async Task ExplanationCancellationAndWindowClose_SuppressLateResult()
    {
        var analyzer = new GatedExplanationAnalyzer();
        var item = Item(1);
        var vm = Create(new FakeReader { Items = new[] { item } }, aiAnalyzer: analyzer);
        vm.InitializeScope(@"D:\Docs");
        await vm.StartAnalysisAsync();
        vm.SelectedCandidate = Assert.Single(vm.Candidates);
        var selected = vm.SelectedCandidate;
        Task request = vm.ExplainSelectedAsync();
        await analyzer.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        vm.OnWindowClosing();
        analyzer.FirstResult.TrySetResult(new CleanupAIResult(new CleanupAIRequest(selected!.Candidate),
            AIConfidenceLevel.High, "late answer", new[] { "late warning" }));
        await request.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.DoesNotContain("late answer", vm.ExplanationText);
        Assert.DoesNotContain("late warning", vm.ExplanationWarnings);
        Assert.False(vm.IsLoadingExplanation);
    }

    [Fact]
    public async Task SelectionTotal_DoesNotOverflowLong()
    {
        var vm = Create(new FakeReader { Items = new[] { Item(1), Item(2) } },
            new FakeAnalyzer((item, _) => Candidate(item, JunkRiskLevel.Safe, CleanupRecommendation.Recommended, long.MaxValue)));
        vm.InitializeScope(@"D:\Docs"); await vm.StartAnalysisAsync();
        Assert.Equal(2m * long.MaxValue, vm.SelectedEstimatedBytes);
    }

    [Fact]
    public async Task RepeatedAnalysis_ClearsOldRowsAndIsolatesSelection()
    {
        var reader = new FakeReader { Items = new[] { Item(1) } };
        var vm = Create(reader); vm.InitializeScope(@"D:\Docs"); await vm.StartAnalysisAsync();
        var old = Assert.Single(vm.Candidates);
        reader.Items = new[] { Item(2), Item(3) };
        vm.InitializeScope(@"D:\Other"); await vm.StartAnalysisAsync();
        Assert.Equal(new long[] { 2, 3 }, vm.Candidates.Select(x => x.Candidate.Item.Id));
        Assert.Equal(2, vm.AnalyzedCount); Assert.Equal(2, vm.SelectedCount);
        old.IsSelected = false;
        Assert.Equal(2, vm.SelectedCount);
        Assert.Equal(@"D:\Other", reader.Scopes.Last());
    }

    [Fact]
    public async Task CandidateCap_StopsAnalysisAndClearlyReportsPartialResults()
    {
        var analyzer = new FakeAnalyzer();
        var vm = Create(new FakeReader { Items = Enumerable.Range(1, 1000).Select(x => Item(x)).ToArray() }, analyzer, limit: 3);
        vm.InitializeScope(@"D:\Docs"); await vm.StartAnalysisAsync();
        Assert.Equal(3, vm.CandidateCount); Assert.Equal(3, vm.AnalyzedCount); Assert.Equal(3, analyzer.Calls);
        Assert.True(vm.IsPartial); Assert.Contains("部分结果", vm.StatusMessage); Assert.Contains("未完成", vm.StatusMessage);
    }

    [Fact]
    public async Task RealDefaultCap_RemainsBoundedAtFiveThousandAcrossManyPages()
    {
        var analyzer = new FakeAnalyzer(); var reader = new FakeReader { Items = Enumerable.Range(1, 6000).Select(x => Item(x)).ToArray() };
        var vm = Create(reader, analyzer); vm.InitializeScope(@"D:\Docs"); await vm.StartAnalysisAsync();
        Assert.Equal(5000, vm.Candidates.Count); Assert.Equal(5000, analyzer.Calls);
        Assert.Equal(20, reader.Calls); Assert.True(vm.IsPartial);
    }

    [Fact]
    public async Task ReplacedStaleIndexItem_DoesNotBecomeSelectedOrActionableCandidate()
    {
        string root = Path.Combine(Path.GetTempPath(), $"SmartFileAI_StaleIndex_{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        string path = Path.Combine(root, "old.tmp");
        File.WriteAllText(path, "file A");
        DateTime modifiedUtc = DateTime.UtcNow.AddDays(-10);
        File.SetLastWriteTimeUtc(path, modifiedUtc);
        var identityA = new WindowsFileIdentityProvider().GetCurrentIdentity(path);
        string dbPath = Path.Combine(root, "stale-index.db");
        try
        {
            using var repository = new FileRepository(dbPath);
            using var context = new SmartFileAIDbContext(dbPath);
            await context.InitializeDatabaseAsync();
            await repository.BulkInsertOrUpdateAsync(new[]
            {
                new FileItem
                {
                    Name = "old.tmp", FullPath = path, ParentPath = root, IsDirectory = false,
                    Size = 6, Extension = ".tmp", CreatedTime = DateTime.UtcNow,
                    ModifiedTime = modifiedUtc, VolumeSerial = identityA.VolumeSerialHex, FileId = identityA.FileIdHex
                }
            });
            File.Delete(path);
            File.WriteAllText(path, "file B");
            File.SetLastWriteTimeUtc(path, modifiedUtc);
            var identityB = new WindowsFileIdentityProvider().GetCurrentIdentity(path);
            Assert.False(identityA.IsSameObject(identityB));

            var vm = new CleanupCandidatesViewModel(
                new SqliteCleanupIndexReader(dbPath),
                new RuleBasedCleanupAnalyzer(),
                new ImmediateScheduler(),
                CleanupCandidatesViewModel.DefaultCandidateLimit,
                repository);
            vm.InitializeScope(root);
            await vm.StartAnalysisAsync();

            var candidate = Assert.Single(vm.Candidates).Candidate;
            Assert.NotEqual(JunkRiskLevel.Safe, candidate.RiskLevel);
            Assert.NotEqual(CleanupRecommendation.Recommended, candidate.RecommendedAction);
            Assert.False(candidate.IsSelected);
            Assert.DoesNotContain(vm.Candidates, row => row.IsEligibleForSelection);
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ReferenceTime_IsOneStableUtcValueForEveryPage()
    {
        var analyzer = new FakeAnalyzer();
        var vm = Create(new FakeReader { Items = Enumerable.Range(1, 600).Select(x => Item(x)).ToArray() }, analyzer);
        vm.InitializeScope(@"D:\Docs"); await vm.StartAnalysisAsync();
        Assert.Equal(600, analyzer.Times.Count);
        Assert.Single(analyzer.Times.Distinct());
        Assert.All(analyzer.Times, time => Assert.Equal(DateTimeKind.Utc, time.Kind));
    }

    [Fact]
    public async Task UiNotifications_AreBatchedRatherThanDispatchedPerItem()
    {
        var scheduler = new ImmediateScheduler();
        var vm = Create(new FakeReader { Items = Enumerable.Range(1, 256).Select(x => Item(x)).ToArray() }, scheduler: scheduler);
        int notifications = 0;
        ((INotifyCollectionChanged)vm.Candidates).CollectionChanged += (_, _) => notifications++;
        vm.InitializeScope(@"D:\Docs"); await vm.StartAnalysisAsync();
        Assert.Equal(256, vm.CandidateCount);
        Assert.Equal(5, notifications); // one clear + four 64-row Reset notifications
        Assert.Equal(6, scheduler.Calls); // four batches, terminal status and final running state
    }

    [Fact]
    public async Task Cancellation_StopsReaderRetainsCompletedBatchesAndAllowsNextRun()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reader = new FakeReader { Items = new[] { Item(1) }, OnRead = async (cursor, token) =>
        {
            if (cursor > 0) { entered.TrySetResult(); await Task.Delay(Timeout.Infinite, token); }
        }};
        var vm = Create(reader); vm.InitializeScope(@"D:\Docs");
        Task run = vm.StartAnalysisAsync(); await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(vm.IsRunning); Assert.True(vm.CancelAnalysisCommand.CanExecute(null));
        Assert.False(vm.StartAnalysisCommand.CanExecute(null));
        await vm.StartAnalysisAsync(); Assert.Equal(2, reader.Calls); // no concurrent second run
        Assert.Throws<InvalidOperationException>(() => vm.InitializeScope(@"D:\Other"));
        vm.CancelAnalysis(); await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(vm.IsRunning); Assert.True(vm.IsPartial); Assert.Equal(1, vm.CandidateCount);
        Assert.Contains("取消", vm.StatusMessage);
        reader.OnRead = null; reader.Items = new[] { Item(2) };
        await vm.StartAnalysisAsync();
        Assert.Equal(2, Assert.Single(vm.Candidates).Candidate.Item.Id); Assert.False(vm.IsPartial);
    }

    [Fact]
    public async Task CancelDuringUnpublishedBatch_PreservesActualCompletedCount()
    {
        CleanupCandidatesViewModel? vm = null;
        var analyzer = new FakeAnalyzer((item, _) =>
        {
            if (item.Id == 2) vm!.CancelAnalysis();
            return Candidate(item, JunkRiskLevel.Safe, CleanupRecommendation.Recommended, 1);
        });
        vm = Create(new FakeReader { Items = new[] { Item(1), Item(2), Item(3) } }, analyzer);
        vm.InitializeScope(@"D:\Docs"); await vm.StartAnalysisAsync();
        Assert.Equal(2, vm.AnalyzedCount); Assert.Equal(2, vm.CandidateCount); Assert.True(vm.IsPartial);
    }

    [Fact]
    public async Task WindowClose_CancelsAndSuppressesLateResultsEvenWhenReaderIgnoresCancellation()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reader = new FakeReader { Items = new[] { Item(1) }, OnRead = async (_, _) => { entered.TrySetResult(); await release.Task; } };
        var vm = Create(reader); vm.InitializeScope(@"D:\Docs"); Task run = vm.StartAnalysisAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        vm.OnWindowClosing(); release.TrySetResult(); await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(vm.Candidates); Assert.Equal(0, vm.AnalyzedCount); Assert.Equal(0, vm.SelectedCount);
        Assert.False(vm.CanStartAnalysis);
        await vm.StartAnalysisAsync(); Assert.Equal(1, reader.Calls);
    }

    [Fact]
    public async Task ReaderOrAnalyzerErrors_AreObservedAndNeverReportedAsComplete()
    {
        var reader = new FakeReader { OnRead = (_, _) => throw new IOException("test index failure") };
        var vm = Create(reader); vm.InitializeScope(@"D:\Docs"); await vm.StartAnalysisAsync();
        Assert.True(vm.IsPartial); Assert.False(vm.IsRunning); Assert.Contains("test index failure", vm.StatusMessage);
        reader.OnRead = null; reader.Items = new[] { Item(1) };
        vm = Create(reader, new FakeAnalyzer((_, _) => throw new IOException("test analyzer failure")));
        vm.InitializeScope(@"D:\Docs"); await vm.StartAnalysisAsync();
        Assert.True(vm.IsPartial); Assert.False(vm.IsRunning); Assert.Contains("test analyzer failure", vm.StatusMessage);
    }

    [Fact]
    public async Task BrokenReaderCursor_FailsRatherThanLoopingForever()
    {
        var reader = new FakeReader { Items = new[] { Item(0) }, IgnoreCursor = true };
        var vm = Create(reader); vm.InitializeScope(@"D:\Docs"); await vm.StartAnalysisAsync();
        Assert.True(vm.IsPartial); Assert.Contains("严格递增", vm.StatusMessage); Assert.Equal(1, reader.Calls);
    }

    [Fact]
    public async Task EmptyIndex_CompletesWithZeroCounts()
    {
        var vm = Create(new FakeReader()); vm.InitializeScope(@"D:\Docs"); await vm.StartAnalysisAsync();
        Assert.Empty(vm.Candidates); Assert.Equal(0, vm.AnalyzedCount); Assert.Equal(0m, vm.SelectedEstimatedBytes);
        Assert.False(vm.IsPartial); Assert.Contains("完成", vm.StatusMessage);
    }

    [Fact]
    public async Task NonCandidateRows_AreStillCountedAndPagedWithoutAccumulation()
    {
        var reader = new FakeReader { Items = Enumerable.Range(1, 600).Select(x => Item(x)).ToArray() };
        var analyzer = new FakeAnalyzer((_, _) => null);
        var vm = Create(reader, analyzer); vm.InitializeScope(@"D:\Docs"); await vm.StartAnalysisAsync();
        Assert.Equal(600, vm.AnalyzedCount); Assert.Equal(600, analyzer.Calls);
        Assert.Equal(4, reader.Calls); Assert.Empty(vm.Candidates); Assert.False(vm.IsPartial);
    }

    [Fact]
    public async Task QueuedUiBatch_CannotRepopulateClosedWindow()
    {
        var scheduler = new QueuedScheduler();
        var vm = new CleanupCandidatesViewModel(new FakeReader { Items = new[] { Item(1) } }, new FakeAnalyzer(), scheduler);
        vm.InitializeScope(@"D:\Docs"); Task run = vm.StartAnalysisAsync();
        await scheduler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        vm.OnWindowClosing(); scheduler.Release.TrySetResult();
        await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(vm.Candidates); Assert.Equal(0, vm.AnalyzedCount);
        Assert.Equal(0, vm.SelectedCount); Assert.False(vm.IsRunning);
    }

    [Fact]
    public async Task ActualSqliteAndAnalyzerIntegration_IsReadOnlyAndNeverUsesDeleteService()
    {
        string root = Path.Combine(Path.GetTempPath(), "SmartFileAI_ExplorerIntegration_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string path = Path.Combine(root, "old.tmp"); File.WriteAllText(path, "payload");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-10));
            var identity = new WindowsFileIdentityProvider().GetCurrentIdentity(path);
            string dbPath = Path.Combine(root, "index.db");
            await using (var db = new SmartFileAIDbContext(dbPath))
            {
                await db.InitializeDatabaseAsync();
                db.Files.Add(new FileItem { Name = "old.tmp", FullPath = path, ParentPath = root, Size = 999,
                    Extension = ".tmp", ModifiedTime = File.GetLastWriteTimeUtc(path), Attributes = File.GetAttributes(path),
                    VolumeSerial = identity.VolumeSerialHex, FileId = identity.FileIdHex });
                await db.SaveChangesAsync();
            }
            var spy = new NoDeletionService();
            var vm = new CleanupCandidatesViewModel(new SqliteCleanupIndexReader(dbPath), new RuleBasedCleanupAnalyzer(spy), new ImmediateScheduler());
            vm.InitializeScope(root); await vm.StartAnalysisAsync();
            var row = Assert.Single(vm.Candidates);
            Assert.True(row.IsEligibleForSelection); Assert.Equal(7m, vm.SelectedEstimatedBytes);
            Assert.Equal(1, spy.LockCalls); Assert.Equal(0, spy.DeleteCalls);
            Assert.Equal("payload", File.ReadAllText(path));
            Assert.NotEmpty(row.Evidence); Assert.Contains("恢复", row.ReversibilityExplanation);
            await using var verify = new SmartFileAIDbContext(dbPath);
            Assert.Equal(1, verify.Files.Count()); Assert.Equal(0, verify.OperationLogs.Count());
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void RealDiRegistrations_ResolveIndependentWindowViewModelsAndExistingAnalyzer()
    {
        var services = new ServiceCollection(); var spy = new NoDeletionService();
        services.AddSingleton<IFileOperationService>(spy);
        services.AddCleanupExplorer(Path.Combine(Path.GetTempPath(), "unused-" + Guid.NewGuid().ToString("N") + ".db"), new ImmediateScheduler());
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        var first = provider.GetRequiredService<CleanupCandidatesViewModel>();
        var second = provider.GetRequiredService<CleanupCandidatesViewModel>();
        Assert.NotSame(first, second);
        Assert.IsType<SqliteCleanupIndexReader>(provider.GetRequiredService<ICleanupIndexReader>());
        Assert.IsType<RuleBasedCleanupAnalyzer>(provider.GetRequiredService<ICleanupAnalyzer>());
        Assert.Equal(0, spy.DeleteCalls); Assert.Equal(0, spy.LockCalls);
    }

    private static FileItem Item(long id) => new() { Id = id, FullPath = $@"D:\Docs\item{id}.tmp", Name = $"item{id}.tmp", Size = 999 };
    private static CleanupCandidate Candidate(FileItem item, JunkRiskLevel risk, CleanupRecommendation action, long bytes,
        AnalyzedObjectIdentity? identity = null)
        => new(item, JunkCategory.TemporaryFile, risk, action, "测试分析原因", new[] { "测试证据" }, bytes,
            analyzedObjectIdentity: identity);
    private static CleanupCandidatesViewModel Create(FakeReader reader, FakeAnalyzer? analyzer = null,
        int limit = 5000, ImmediateScheduler? scheduler = null, IAICleanupAnalyzer? aiAnalyzer = null,
        IBatchQuarantineCoordinator? batchQuarantine = null, IBatchQuarantineConfirmation? batchConfirmation = null)
        => new(reader, analyzer ?? new FakeAnalyzer(), scheduler ?? new ImmediateScheduler(), limit,
            batchQuarantine: batchQuarantine, batchConfirmation: batchConfirmation, aiAnalyzer: aiAnalyzer);

    private sealed class FakeReader : ICleanupIndexReader
    {
        public IReadOnlyList<FileItem> Items { get; set; } = Array.Empty<FileItem>();
        public int Calls { get; private set; }
        public List<string> Scopes { get; } = new();
        public bool IgnoreCursor { get; init; }
        public Func<long, CancellationToken, Task>? OnRead { get; set; }
        public async Task<IReadOnlyList<FileItem>> GetIndexPageAsync(string scope, long cursor, int size, CancellationToken token = default)
        {
            Calls++; Scopes.Add(scope);
            if (OnRead is not null) await OnRead(cursor, token);
            return Items.Where(x => IgnoreCursor || x.Id > cursor).OrderBy(x => x.Id).Take(size).ToArray();
        }
    }
    private sealed class GatedExplanationAnalyzer : IAICleanupAnalyzer
    {
        private int _calls;
        public TaskCompletionSource FirstStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<CleanupAIResult> FirstResult { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<CleanupAIResult> AnalyzeAsync(CleanupAIRequest request, CancellationToken cancellationToken = default)
        {
            int call = Interlocked.Increment(ref _calls);
            if (call == 1)
            {
                FirstStarted.TrySetResult();
                return await FirstResult.Task.ConfigureAwait(false);
            }
            int id = request.FileName.EndsWith("2.tmp", StringComparison.Ordinal) ? 2 : 1;
            return new CleanupAIResult(request, AIConfidenceLevel.Medium, $"candidate {id}", new[] { $"candidate-{id} warning" });
        }
    }

    private sealed class GatedBatchQuarantine : IBatchQuarantineCoordinator
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<BatchQuarantineReport> QuarantineBatchAsync(IEnumerable<string> fullPaths,
            IProgress<(int Completed, int Total, string CurrentPath)>? progress = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException("The test requires identity-bound targets.");

        public async Task<BatchQuarantineReport> QuarantineBatchAsync(
            IEnumerable<(string FullPath, FileObjectIdentity ExpectedIdentity)> targets,
            IProgress<(int Completed, int Total, string CurrentPath)>? progress = null,
            CancellationToken cancellationToken = default)
        {
            var targetList = targets.ToArray();
            Started.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            var results = targetList.Select(target => new BatchQuarantineItemResult(target.FullPath,
                Path.GetFileName(target.FullPath), new QuarantineOutcome(QuarantineStatus.Quarantined, "test success")))
                .ToArray();
            return new BatchQuarantineReport(results, results.Length, wasCancelled: false);
        }
    }

    private sealed class RecordingBatchConfirmation : IBatchQuarantineConfirmation
    {
        public long[] CandidateIds { get; private set; } = Array.Empty<long>();
        public decimal EstimatedBytes { get; private set; }
        public bool ConfirmBatchQuarantine(IReadOnlyList<CleanupCandidateRowViewModel> candidates, decimal estimatedBytes)
        {
            CandidateIds = candidates.Select(candidate => candidate.Candidate.Item.Id).ToArray();
            EstimatedBytes = estimatedBytes;
            return true;
        }
    }

    private sealed class RecordingBatchQuarantine : IBatchQuarantineCoordinator
    {
        public (string FullPath, FileObjectIdentity ExpectedIdentity)[] Targets { get; private set; }
            = Array.Empty<(string FullPath, FileObjectIdentity ExpectedIdentity)>();

        public Task<BatchQuarantineReport> QuarantineBatchAsync(IEnumerable<string> fullPaths,
            IProgress<(int Completed, int Total, string CurrentPath)>? progress = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException("The test requires identity-bound targets.");

        public Task<BatchQuarantineReport> QuarantineBatchAsync(
            IEnumerable<(string FullPath, FileObjectIdentity ExpectedIdentity)> targets,
            IProgress<(int Completed, int Total, string CurrentPath)>? progress = null,
            CancellationToken cancellationToken = default)
        {
            Targets = targets.ToArray();
            var results = Targets.Select(target => new BatchQuarantineItemResult(target.FullPath,
                Path.GetFileName(target.FullPath), new QuarantineOutcome(QuarantineStatus.Quarantined, "test success")))
                .ToArray();
            return Task.FromResult(new BatchQuarantineReport(results, results.Length, wasCancelled: false));
        }
    }

    private sealed class FakeAnalyzer(Func<FileItem, DateTime, CleanupCandidate?>? rule = null) : ICleanupAnalyzer
    {
        public int Calls { get; private set; }
        public List<DateTime> Times { get; } = new();
        public CleanupCandidate? Analyze(FileItem item, DateTime time)
        {
            Calls++; Times.Add(time);
            return rule is null ? Candidate(item, JunkRiskLevel.Safe, CleanupRecommendation.Recommended, 1) : rule(item, time);
        }
    }
    private sealed class ImmediateScheduler : ICleanupUiScheduler
    {
        public int Calls { get; private set; }
        public Task InvokeAsync(Action action, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested(); Calls++; action(); return Task.CompletedTask;
        }
    }
    private sealed class QueuedScheduler : ICleanupUiScheduler
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task InvokeAsync(Action action, CancellationToken token = default)
        {
            Entered.TrySetResult(); await Release.Task;
            action(); // Deliberately does not honor cancellation: the run/close guard must reject stale publication.
        }
    }
    private sealed class NoDeletionService : IFileOperationService
    {
        private readonly FileOperationService _real = new();
        public int LockCalls { get; private set; }
        public int DeleteCalls { get; private set; }
        public bool IsFileLocked(string path) { LockCalls++; return _real.IsFileLocked(path); }
        public Task<OperationResultType> DeleteAsync(string path, FileOperationType operation)
        {
            DeleteCalls++; throw new InvalidOperationException("Read-only explorer attempted deletion.");
        }
    }
}
