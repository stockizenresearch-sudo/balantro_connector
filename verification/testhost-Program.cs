using System;
public static class HostProgram
{
    public static int Main(string[] a)
    {
        int p = int.Parse(a[1]); int q = a.Length > 2 ? int.Parse(a[2]) : 0;
        string r;
        switch (a[0])
        {
            case "TestRunner": r = TestRunner.Run(p, q); break;
            case "Test13": r = Test13.Run(p, q); break;
            case "Test14": r = Test14.Run(p); break;
            case "Test171": r = Test171.Run(p); break;
            case "Test1714": r = Test1714.Run(p); break;
            case "Test1716": r = Test1716.Run(p); break;
            case "Test1717": r = Test1717.Run(p); break;
            case "Test1718": r = Test1718.Run(p); break;
            case "Test1719": r = Test1719.Run(p); break;
            default: r = "unknown " + a[0]; break;
        }
        Console.WriteLine(r); return 0;
    }
}
