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

    public static bool FailsWith<T>(Action test) where T : Exception
    {
        try { test(); return false; }
        catch (T) { return true; }
    }

    static bool Rejected(Exception error) => error is IOException or InvalidDataException or OverflowException or ArgumentException;

    public static void Throws(Action test)
    {
        try { test(); }
        catch (Exception error) when (Rejected(error)) { return; }
        throw new Exception("Expected rejection");
    }

    public static async Task ThrowsAsync(Func<Task> test)
    {
        try { await test(); }
        catch (Exception error) when (Rejected(error)) { return; }
        throw new Exception("Expected rejection");
    }
}
