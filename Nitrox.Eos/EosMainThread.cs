using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace Nitrox.Eos;

public static class EosMainThread
{
    /// <summary>
    ///     Blocks the main thread of a console app until the task ends, while letting Epic Online Services work.
    /// </summary>
    /// <remarks>
    ///     On macOS, the SDK only gets answers to its web requests while the run loop of the main thread is running. Apps with a
    ///     window, like the game, do this already. Without it, login never completes.
    /// </remarks>
    public static void Wait(Task task)
    {
#if NITROX_EOS
        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            IntPtr mode = CFStringCreateWithCString(IntPtr.Zero, "kCFRunLoopDefaultMode", CF_STRING_ENCODING_UTF8);
            while (!task.IsCompleted)
            {
                if (CFRunLoopRunInMode(mode, 0.25, 0) == CF_RUN_LOOP_RUN_FINISHED)
                {
                    // Nothing uses the run loop yet, in which case it returns immediately.
                    ((IAsyncResult)task).AsyncWaitHandle.WaitOne(100);
                }
            }
        }
#endif
        task.GetAwaiter().GetResult();
    }

#if NITROX_EOS
    private const string CORE_FOUNDATION = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const uint CF_STRING_ENCODING_UTF8 = 0x08000100;
    private const int CF_RUN_LOOP_RUN_FINISHED = 1;

    [DllImport(CORE_FOUNDATION)]
    private static extern int CFRunLoopRunInMode(IntPtr mode, double seconds, byte returnAfterSourceHandled);

    [DllImport(CORE_FOUNDATION)]
    private static extern IntPtr CFStringCreateWithCString(IntPtr allocator, [MarshalAs(UnmanagedType.LPStr)] string text, uint encoding);
#endif
}
