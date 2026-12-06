using System.Runtime.InteropServices;

namespace DockWarden.App.Storage;

/// <summary>
/// Moves a file or folder to the Recycle Bin with the shell (undoable). No confirmation from the shell for a normal
/// recycle (the app already asked), but Windows still warns if an item is too big to recycle and would be deleted permanently.
/// </summary>
internal static class RecycleBin
{
    private const uint FoDelete = 3;
    private const ushort FofNoConfirmation = 0x10, FofAllowUndo = 0x40, FofWantNukeWarning = 0x4000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileOpStruct
    {
        public IntPtr Hwnd;
        public uint Func;
        public string From;
        public string? To;
        public ushort Flags;
        public int AnyOperationsAborted;
        public IntPtr NameMappings;
        public string? ProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHFileOperationW")]
    private static extern int SHFileOperation(ref ShFileOpStruct op);

    public sealed record Result(bool Ok, bool Aborted, int Code);

    public static Task<Result> SendAsync(string path, IntPtr owner)
    {
        var tcs = new TaskCompletionSource<Result>();
        var thread = new Thread(() =>
        {
            try
            {
                var op = new ShFileOpStruct
                {
                    Hwnd = owner,
                    Func = FoDelete,
                    From = path + "\0", // double-null terminated list
                    Flags = (ushort)(FofAllowUndo | FofNoConfirmation | FofWantNukeWarning),
                };
                var code = SHFileOperation(ref op);
                tcs.SetResult(new Result(code == 0 && op.AnyOperationsAborted == 0, op.AnyOperationsAborted != 0, code));
            }
            catch (Exception ex) { tcs.SetException(ex); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        return tcs.Task;
    }
}
