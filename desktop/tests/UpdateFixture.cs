using System;
using System.IO;
using System.Threading;
internal static class UpdateFixture
{
    private static int Main()
    {
        string root=Environment.GetEnvironmentVariable("DEADDOCK_TEST_ROOT");
#if OLD
        string trigger=Path.Combine(root,"trigger.txt");
        if(File.Exists(trigger)) {
            string transaction=File.ReadAllText(trigger); File.Delete(trigger);
            File.WriteAllText(Environment.GetEnvironmentVariable("DEADDOCK_UPDATE_REQUEST"),transaction);
            return 42;
        }
        File.WriteAllText(Path.Combine(root,"old-started.txt"),"restored");
#elif FAIL
        return 1;
#elif HANG
        Thread.Sleep(90000);
#else
        File.WriteAllText(Environment.GetEnvironmentVariable("DEADDOCK_UPDATE_READY"),"v9999.0.0");
        File.WriteAllText(Path.Combine(root,"new-started.txt"),"updated");
#endif
        Thread.Sleep(8000);
        return 0;
    }
}
