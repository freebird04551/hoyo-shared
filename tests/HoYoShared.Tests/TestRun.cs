// One counter per suite. A test is reported only after all its checks have completed.
internal sealed class TestRun
{
    public int Passed { get; private set; }

    public void Check(string name, bool passed)
    {
        if (!passed) throw new Exception(name);
        Passed++;
        Console.WriteLine("PASS " + name);
    }

    public void Check(string name, Func<bool> check) => Check(name, check());

    public void Run(string name, Action test)
    {
        test();
        Check(name, true);
    }

    public async Task RunAsync(string name, Func<Task> test)
    {
        await test();
        Check(name, true);
    }

    public static void Assert(bool condition, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(condition))] string? expression = null)
    {
        if (!condition) throw new Exception("Assertion failed: " + expression);
    }

    public static bool FailsWith<T>(Action test) where T : Exception => FailsWith(test, error => error is T);

    public static bool FailsWith(Action test, Func<Exception, bool> expected)
    {
        try { test(); return false; }
        catch (Exception error) when (expected(error)) { return true; }
    }

    public static async Task<bool> FailsWithAsync(Func<Task> test, Func<Exception, bool> expected)
    {
        try { await test(); return false; }
        catch (Exception error) when (expected(error)) { return true; }
    }

    static bool Rejected(Exception error) => error is IOException or InvalidDataException or OverflowException or ArgumentException;

    public static void Throws(Action test)
    {
        if (!FailsWith(test, Rejected)) throw new Exception("Expected rejection");
    }

    public static async Task ThrowsAsync(Func<Task> test)
    {
        if (!await FailsWithAsync(test, Rejected)) throw new Exception("Expected rejection");
    }
}
