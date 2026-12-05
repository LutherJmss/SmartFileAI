using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using SmartFileAI.Core.Models.Enums;

namespace SmartFileAI.FileOperations.Native;

public sealed record RecycleExecutionResult(OperationResultType Result, string? ErrorMessage, int RawCode);

[ComImport]
[Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IShellItem
{
    // Opaque pointer interface. The executor never dereferences it.
}

[ComImport]
[Guid("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IFileOperation
{
    [PreserveSig] int Advise(IntPtr pfops, out uint pdwCookie);
    [PreserveSig] int Unadvise(uint dwCookie);

    [PreserveSig] int SetOperationFlags(uint dwOperationFlags);
    [PreserveSig] int SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string pszMessage);
    [PreserveSig] int SetProgressDialog(IntPtr popd);
    [PreserveSig] int SetProperties(IntPtr pproparray);
    [PreserveSig] int SetOwnerWindow(IntPtr hwndOwner);

    [PreserveSig] int ApplyPropertiesToItem(IShellItem psiItem);
    [PreserveSig] int ApplyPropertiesToItems(IntPtr punkItems);

    [PreserveSig] int RenameItem(IShellItem psiItem, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName, IntPtr pfopsItem);
    [PreserveSig] int RenameItems(IntPtr pUnkItems, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName);

    [PreserveSig] int MoveItem(IShellItem psiItem, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName, IntPtr pfopsItem);
    [PreserveSig] int MoveItems(IntPtr punkItems, IShellItem psiDestinationFolder);

    [PreserveSig] int CopyItem(IShellItem psiItem, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string pszCopyName, IntPtr pfopsItem);
    [PreserveSig] int CopyItems(IntPtr punkItems, IShellItem psiDestinationFolder);

    [PreserveSig] int DeleteItem(IShellItem psiItem, IntPtr pfopsItem);
    [PreserveSig] int DeleteItems(IntPtr punkItems);

    [PreserveSig] int NewItem(IShellItem psiDestinationFolder, uint dwFileAttributes, [MarshalAs(UnmanagedType.LPWStr)] string pszName, [MarshalAs(UnmanagedType.LPWStr)] string pszTemplateName, IntPtr pfopsItem);
    [PreserveSig] int PerformOperations();

    [PreserveSig] int GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool pfAnyOperationsAborted);
}

[ComImport]
[Guid("3ad05575-8857-4850-9277-11b85bdb8e09")]
internal class FileOperationClass { }

/// <summary>
/// Per-item progress sink. The decisive evidence is <c>PostDeleteItem</c>'s
/// <c>psiNewlyCreated</c>: it is non-null only when the Shell actually placed the item in the
/// Recycle Bin. A null value means the item was not recycled (for example, permanently deleted).
/// </summary>
[ComImport]
[Guid("04b0f1a7-9490-44bc-96e1-4296a31252e2")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IFileOperationProgressSink
{
    [PreserveSig] int StartOperations();
    [PreserveSig] int FinishOperations(int hrResult);
    [PreserveSig] int PreRenameItem(uint dwFlags, IntPtr psiItem, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName);
    [PreserveSig] int PostRenameItem(uint dwFlags, IntPtr psiItem, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName, int hrRename, IntPtr psiNewlyCreated);
    [PreserveSig] int PreMoveItem(uint dwFlags, IntPtr psiItem, IntPtr psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName);
    [PreserveSig] int PostMoveItem(uint dwFlags, IntPtr psiItem, IntPtr psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName, int hrMove, IntPtr psiNewlyCreated);
    [PreserveSig] int PreCopyItem(uint dwFlags, IntPtr psiItem, IntPtr psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName);
    [PreserveSig] int PostCopyItem(uint dwFlags, IntPtr psiItem, IntPtr psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName, int hrCopy, IntPtr psiNewlyCreated);
    [PreserveSig] int PreDeleteItem(uint dwFlags, IntPtr psiItem);
    [PreserveSig] int PostDeleteItem(uint dwFlags, IntPtr psiItem, int hrDelete, IntPtr psiNewlyCreated);
    [PreserveSig] int PreNewItem(uint dwFlags, IntPtr psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName);
    [PreserveSig] int PostNewItem(uint dwFlags, IntPtr psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName, [MarshalAs(UnmanagedType.LPWStr)] string pszTemplateName, uint dwFileAttributes, int hrNew, IntPtr psiNewItem);
    [PreserveSig] int UpdateProgress(uint iWorkTotal, uint iWorkSoFar);
    [PreserveSig] int ResetTimer();
    [PreserveSig] int PauseTimer();
    [PreserveSig] int ResumeTimer();
}

[ComVisible(true)]
[ClassInterface(ClassInterfaceType.None)]
internal sealed class RecycleProgressSink : IFileOperationProgressSink
{
    // TSF_DELETE_RECYCLE_IF_POSSIBLE (0x80) is set by the Shell only when the item will be
    // placed in the Recycle Bin. If it is absent in PreDeleteItem, the Shell is about to perform
    // an irreversible delete, so we abort before it happens.
    private const uint TSF_DELETE_RECYCLE_IF_POSSIBLE = 0x00000080;
    private const int E_ABORT = unchecked((int)0x80004004);

    public bool PreDeleteCalled { get; private set; }
    public bool PreDeleteSawRecycleFlag { get; private set; }
    public bool PreDeleteAborted { get; private set; }
    public uint PreDeleteFlags { get; private set; }
    public bool PostDeleteCalled { get; private set; }
    public int PostDeleteHr { get; private set; }
    public bool NewlyCreatedPresent { get; private set; }

    public int StartOperations() => 0;
    public int FinishOperations(int hrResult) => 0;
    public int PreRenameItem(uint dwFlags, IntPtr psiItem, string pszNewName) => 0;
    public int PostRenameItem(uint dwFlags, IntPtr psiItem, string pszNewName, int hrRename, IntPtr psiNewlyCreated) => 0;
    public int PreMoveItem(uint dwFlags, IntPtr psiItem, IntPtr psiDestinationFolder, string pszNewName) => 0;
    public int PostMoveItem(uint dwFlags, IntPtr psiItem, IntPtr psiDestinationFolder, string pszNewName, int hrMove, IntPtr psiNewlyCreated) => 0;
    public int PreCopyItem(uint dwFlags, IntPtr psiItem, IntPtr psiDestinationFolder, string pszNewName) => 0;
    public int PostCopyItem(uint dwFlags, IntPtr psiItem, IntPtr psiDestinationFolder, string pszNewName, int hrCopy, IntPtr psiNewlyCreated) => 0;
    public int PreDeleteItem(uint dwFlags, IntPtr psiItem)
    {
        PreDeleteCalled = true;
        PreDeleteFlags = dwFlags;
        PreDeleteSawRecycleFlag = (dwFlags & TSF_DELETE_RECYCLE_IF_POSSIBLE) != 0;

        if (!PreDeleteSawRecycleFlag)
        {
            PreDeleteAborted = true;
            return E_ABORT;
        }

        return 0;
    }
    public int PostDeleteItem(uint dwFlags, IntPtr psiItem, int hrDelete, IntPtr psiNewlyCreated)
    {
        PostDeleteCalled = true;
        PostDeleteHr = hrDelete;
        NewlyCreatedPresent = psiNewlyCreated != IntPtr.Zero;
        return 0;
    }
    public int PreNewItem(uint dwFlags, IntPtr psiDestinationFolder, string pszNewName) => 0;
    public int PostNewItem(uint dwFlags, IntPtr psiDestinationFolder, string pszNewName, string pszTemplateName, uint dwFileAttributes, int hrNew, IntPtr psiNewItem) => 0;
    public int UpdateProgress(uint iWorkTotal, uint iWorkSoFar) => 0;
    public int ResetTimer() => 0;
    public int PauseTimer() => 0;
    public int ResumeTimer() => 0;
}

public static class WindowsRecycleBinExecutor
{
    private const uint FOFX_RECYCLEONDELETE = 0x00080000;
    private const uint FOF_NOCONFIRMATION = 0x0010;
    private const uint FOF_SILENT = 0x0004;
    private const uint FOF_NOERRORUI = 0x0400;

    private const int ERROR_FILE_NOT_FOUND = 2;
    private const int ERROR_PATH_NOT_FOUND = 3;
    private const int ERROR_ACCESS_DENIED = 5;
    private const int ERROR_SHARING_VIOLATION = 0x20;
    private const int E_ABORT = unchecked((int)0x80004004);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(
        [MarshalAs(UnmanagedType.LPWStr)] string pszPath,
        IntPtr pbc,
        [In] ref Guid riid,
        out IShellItem ppv);

    /// <summary>
    /// Production entry point: pre-flight the target, then run the Shell operation on an STA
    /// thread. Rejections happen before any COM object is created.
    /// </summary>
    public static RecycleExecutionResult Recycle(string fullPath)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return new RecycleExecutionResult(OperationResultType.Failed, "Recycle Bin deletion is only supported on Windows.", -1);
        }

        if (fullPath.StartsWith(@"\\", StringComparison.Ordinal) || fullPath.StartsWith("//", StringComparison.Ordinal))
        {
            return new RecycleExecutionResult(OperationResultType.Failed, "Recycle Bin deletion for UNC paths is not supported.", -1);
        }

        var assessment = RecycleTargetPreflight.Assess(fullPath);
        if (!assessment.IsSupported)
        {
            return new RecycleExecutionResult(OperationResultType.RecycleUnsupported, assessment.Reason, 0);
        }

        return RecycleOnStaThread(fullPath);
    }

    /// <summary>
    /// Test seam: lets callers inject the pre-flight assessment and the side-effecting executor
    /// so the "zero side effects on rejection" contract can be asserted directly.
    /// </summary>
    internal static RecycleExecutionResult Recycle(
        string fullPath,
        Func<string, RecycleTargetAssessment> assess,
        Func<string, RecycleExecutionResult> execute)
    {
        ArgumentNullException.ThrowIfNull(assess);
        ArgumentNullException.ThrowIfNull(execute);

        var assessment = assess(fullPath);
        if (!assessment.IsSupported)
        {
            return new RecycleExecutionResult(OperationResultType.RecycleUnsupported, assessment.Reason, 0);
        }

        return execute(fullPath);
    }

    private static RecycleExecutionResult RecycleOnStaThread(string fullPath)
    {
        // COM operations require an STA thread. If already in an STA context (like WPF UI),
        // execute inline; otherwise spawn an explicitly controlled STA worker.
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            return ExecuteRecycleInSTA(fullPath);
        }

        RecycleExecutionResult? workerResult = null;
        Thread staThread = new Thread(() => workerResult = ExecuteRecycleInSTA(fullPath));
        staThread.SetApartmentState(ApartmentState.STA);
        staThread.IsBackground = true;
        staThread.Start();
        staThread.Join();

        return workerResult ?? new RecycleExecutionResult(OperationResultType.Failed, "STA thread failed to return a valid execution result.", -1);
    }

    private static RecycleExecutionResult ExecuteRecycleInSTA(string fullPath)
    {
        IFileOperation? fileOp = null;
        IShellItem? shellItem = null;
        IntPtr sinkPointer = IntPtr.Zero;
        uint adviseCookie = 0;
        bool advised = false;

        try
        {
            fileOp = (IFileOperation)new FileOperationClass();

            uint flags = FOFX_RECYCLEONDELETE | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI;
            int hr = fileOp.SetOperationFlags(flags);
            if (hr < 0) return HandleError("SetOperationFlags", hr);

            Guid iidShellItem = typeof(IShellItem).GUID;
            hr = SHCreateItemFromParsingName(fullPath, IntPtr.Zero, ref iidShellItem, out shellItem);
            if (hr < 0) return HandleError("SHCreateItemFromParsingName", hr);

            // Register the per-item sink BEFORE queueing/executing the delete. If the sink cannot
            // be registered we must not run the operation: without a per-item result we cannot
            // prove the item entered the Recycle Bin, and a false success is unacceptable.
            var sink = new RecycleProgressSink();
            sinkPointer = Marshal.GetComInterfaceForObject(sink, typeof(IFileOperationProgressSink));
            hr = fileOp.Advise(sinkPointer, out adviseCookie);
            if (hr < 0) return HandleError("Advise", hr);
            advised = true;

            hr = fileOp.DeleteItem(shellItem, IntPtr.Zero);
            if (hr < 0) return HandleError("DeleteItem", hr);

            int performHr = fileOp.PerformOperations();
            int abortHr = fileOp.GetAnyOperationsAborted(out bool aborted);

            return EvaluateCompletion(aborted, abortHr, performHr,
                sink.PreDeleteCalled, sink.PreDeleteSawRecycleFlag, sink.PreDeleteAborted,
                sink.PostDeleteCalled, sink.PostDeleteHr, sink.NewlyCreatedPresent);
        }
        catch (Exception ex)
        {
            return new RecycleExecutionResult(
                OperationResultType.Failed,
                $"Unexpected execution fault during STA recycle: {ex.Message}. Fail-closed.",
                -1);
        }
        finally
        {
            if (advised && fileOp != null)
            {
                try { fileOp.Unadvise(adviseCookie); } catch { /* best effort */ }
            }
            if (sinkPointer != IntPtr.Zero) Marshal.Release(sinkPointer);
            if (shellItem != null) Marshal.ReleaseComObject(shellItem);
            if (fileOp != null) Marshal.ReleaseComObject(fileOp);
        }
    }

    /// <summary>
    /// Pure decision logic for the Shell result.
    ///
    /// Pre-deletion guarantee: PreDeleteItem receives the TRANSFER_SOURCE_FLAGS for the item.
    /// TSF_DELETE_RECYCLE_IF_POSSIBLE is present only when the Shell will put the item in the
    /// Recycle Bin. If it is absent, the sink returns E_ABORT before the delete begins, and this
    /// method reports RecycleUnsupported (file preserved), never success.
    ///
    /// Post-deletion proof: even when the pre-delete flag is present, success additionally
    /// requires a PostDeleteItem callback, a non-negative per-item HRESULT, and a non-null
    /// newly-created item (the item in its Recycle Bin location).
    /// </summary>
    internal static RecycleExecutionResult EvaluateCompletion(
        bool aborted, int abortHr, int performHr,
        bool preDeleteCalled, bool preDeleteSawRecycleFlag, bool preDeleteAborted,
        bool postDeleteCalled, int postDeleteHr, bool newlyCreatedPresent)
    {
        // The Shell told us this item cannot be recycled; the sink already returned E_ABORT
        // before the delete began. The original item must still exist.
        if (preDeleteCalled && (!preDeleteSawRecycleFlag || preDeleteAborted))
        {
            return new RecycleExecutionResult(
                OperationResultType.RecycleUnsupported,
                "Shell 预删除回调未设置 TSF_DELETE_RECYCLE_IF_POSSIBLE；已在删除前中止，原文件已保留。",
                0);
        }

        if (abortHr < 0) return HandleError("GetAnyOperationsAborted", abortHr);

        if (aborted)
        {
            return new RecycleExecutionResult(
                OperationResultType.Failed,
                "回收操作被 Shell 中止；未确认文件进入回收站。若文件仍存在则已保留，请核查。",
                E_ABORT);
        }

        if (performHr < 0) return HandleError("PerformOperations", performHr);

        // Without the pre-delete callback we cannot prove that the irreversible delete was
        // guarded before it happened, even if PostDeleteItem later looks successful.
        if (!preDeleteCalled)
        {
            return new RecycleExecutionResult(
                OperationResultType.RecycleOutcomeUnknown,
                "Shell 未返回删除前回调，无法证明删除前已确认可回收，请立即核查回收站。",
                0);
        }

        if (!postDeleteCalled)
        {
            return new RecycleExecutionResult(
                OperationResultType.RecycleOutcomeUnknown,
                "Shell 未返回逐项删除回调，无法证明文件进入回收站，请立即核查回收站。",
                0);
        }

        if (postDeleteHr < 0)
        {
            return new RecycleExecutionResult(
                OperationResultType.Failed,
                $"逐项删除失败（HRESULT=0x{postDeleteHr:X8}），未确认文件进入回收站，请核查。",
                postDeleteHr);
        }

        if (!newlyCreatedPresent)
        {
            return new RecycleExecutionResult(
                OperationResultType.RecycleOutcomeUnknown,
                "Shell 未返回回收站条目（可能已永久删除），无法证明文件可恢复，请立即核查回收站。",
                0);
        }

        return new RecycleExecutionResult(OperationResultType.Success, null, 0);
    }

    private static RecycleExecutionResult HandleError(string step, int hr)
    {
        OperationResultType failType = MapHResultToResultType(hr);
        return new RecycleExecutionResult(failType, $"COM error during {step}: HRESULT=0x{hr:X8}. Fail-closed.", hr);
    }

    private static OperationResultType MapHResultToResultType(int hresult)
    {
        int win32Error = hresult;
        if ((hresult & 0xFFFF0000) == unchecked((int)0x80070000))
        {
            win32Error = hresult & 0xFFFF;
        }

        return win32Error switch
        {
            ERROR_SHARING_VIOLATION => OperationResultType.FileLocked,
            ERROR_FILE_NOT_FOUND or ERROR_PATH_NOT_FOUND => OperationResultType.NotFound,
            ERROR_ACCESS_DENIED => OperationResultType.PermissionDenied,
            _ => OperationResultType.Failed
        };
    }
}