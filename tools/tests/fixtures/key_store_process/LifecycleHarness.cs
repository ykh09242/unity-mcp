using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using MCPForUnity.Editor.Security;
using FakeProcess = System.Diagnostics.Process;

internal static class LifecycleHarness
{
    private const string LookupFailure = "Credential lookup could not be confirmed.";
    private const string StorageFailure = "Credential storage could not be confirmed.";
    private const string RemovalFailure = "Credential removal could not be confirmed.";
    private static int failures;
    private static int checks;

    public static int Main()
    {
        try
        {
            return RunFixture();
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static int RunFixture()
    {
        var actions = new (string Name, Action Action, string TimeoutFailure)[]
        {
            ("linux availability", () => LinuxSecretToolKeyStore.IsAvailable(), null),
            ("linux get", () => new LinuxSecretToolKeyStore().TryGet("fixture", out _), LookupFailure),
            ("linux set", () => new LinuxSecretToolKeyStore().Set("fixture", "fixture-value"), StorageFailure),
            ("linux delete", () => new LinuxSecretToolKeyStore().Delete("fixture"), RemovalFailure),
            ("mac get", () => CreateMacStore().TryGet("fixture", out _), LookupFailure),
            ("mac delete", () => CreateMacStore().Delete("fixture"), RemovalFailure),
        };
        foreach (var action in actions)
        {
            Check(action.Name + " reaps timed-out children", () =>
            {
                FakeProcess.Completes = false;
                for (int i = 0; i < 100; i++)
                {
                    try
                    {
                        action.Action();
                        Require(action.TimeoutFailure == null, "Operation did not report an unconfirmed timeout");
                    }
                    catch (InvalidOperationException error)
                        when (action.TimeoutFailure != null && error.Message.StartsWith(action.TimeoutFailure, StringComparison.Ordinal))
                    {
                        Require(error.InnerException == null, "Timeout exposed process details");
                    }
                }
                int alive = FakeProcess.All.FindAll(p => p.Running).Count;
                Console.WriteLine("TIMEOUT " + action.Name + ": alive=" + alive);
                Require(FakeProcess.All.Count == 100, "Not all timeout attempts executed");
                Require(alive == 0, "Timed-out child processes survived disposal");
                Require(FakeProcess.All.TrueForAll(p => p.Disposed), "Process handle was not disposed");
                Require(FakeProcess.All.TrueForAll(p => p.StreamsDisposed), "Exposed streams were not disposed");
            });
        }
        Check("linux success preserves value, exit checks and stdin", () =>
        {
            FakeProcess.Completes = true;
            FakeProcess.Output = " fixture-value \r\n";
            var store = new LinuxSecretToolKeyStore();
            Require(store.TryGet("fixture", out string value) && value == " fixture-value ", "Value changed");
            store.Set("fixture", "fixture-input");
            Require(FakeProcess.All[^1].InputValue == "fixture-input", "stdin changed");
            Require(FakeProcess.All.TrueForAll(p => p.Kills == 0 && p.Disposed), "Successful child was killed or not disposed");
            CheckLookupRefusal(store);
        });
        Check("mac success preserves value and structured arguments", () =>
        {
            FakeProcess.Completes = true;
            FakeProcess.Output = " fixture-value \n";
            var store = CreateMacStore();
            Require(store.TryGet("fixture", out string value) && value == " fixture-value ", "Value changed");
            store.Set("fixture", "fixture-input");
            Require(nativeWrites == 1 && FakeProcess.StoredValue == "fixture-input", "Native write not executed");
            Require(FakeProcess.All.TrueForAll(p => !p.StartInfo.ArgumentList.Contains("fixture-input")), "Write disclosed the value in process arguments");
            Require(FakeProcess.All.TrueForAll(p => p.Kills == 0 && p.Disposed), "Successful child was killed or not disposed");
            CheckLookupRefusal(store);
        });
        Check("native refusal clears the attempted value", () =>
        {
            byte[] attempt = null;
            var store = new MacKeychainKeyStore(null, null, null, (_, _, data) =>
            {
                attempt = data;
                return -1;
            });
            RequireSaveRefused(store);
            Require(attempt != null && attempt.Length > 0 && Array.TrueForAll(attempt, b => b == 0), "Native write was skipped or retained clear text");
        });
        Check("read paths drain stdout and stderr asynchronously", () =>
        {
            FakeProcess.Completes = true;
            FakeProcess.ForbidSynchronousRead = true;
            Require(new LinuxSecretToolKeyStore().TryGet("fixture", out _), "Linux used blocking pipe read");
            Require(CreateMacStore().TryGet("fixture", out _), "macOS used blocking pipe read");
            Require(FakeProcess.All.TrueForAll(p => p.AsyncReads == 2), "Both pipes were not drained");
        });
        Check("completed commands release every exposed stream", () =>
        {
            foreach (var action in actions)
                action.Action();
            Require(FakeProcess.All.TrueForAll(p => p.StreamsDisposed), "Completed command retained an exposed stream");
        });
        Check("pending output and input tasks finish when timeout closes pipes", () =>
        {
            FakeProcess.Completes = false;
            FakeProcess.PendingReads = true;
            FakeProcess.PendingWrite = true;
            RequireSaveRefused(new LinuxSecretToolKeyStore());
            var process = FakeProcess.All[^1];
            Require(!process.Running && process.Disposed && process.StreamsDisposed, "Timed-out IO retained owned resources");
            Require(process.IO.TrueForAll(task => task.IsCompleted), "Pipe tasks remained pending after disposal");
        });
        foreach (string stage in new[] { "start", "getter", "read", "write", "dispose" })
            Check(stage + " exception releases all acquired resources", () =>
            {
                FakeProcess.FailureStage = stage;
                if (stage == "dispose")
                    new LinuxSecretToolKeyStore().Set("fixture", "fixture-input");
                else
                    RequireSaveRefused(new LinuxSecretToolKeyStore());
                var process = FakeProcess.All[^1];
                Require(!process.Running && process.Disposed && process.StreamsDisposed, "Exception bypassed owned resource cleanup");
            });
        foreach (bool mac in new[] { false, true })
        {
            foreach (bool replacing in new[] { false, true })
            {
                foreach (string failure in new[] { "nonzero", "start", "timeout" })
                    Check((mac ? "mac" : "linux") + (replacing ? " replacement " : " initial save ") + failure + " refuses unconfirmed save", () =>
                    {
                        FakeProcess.TrackStoredValue = true;
                        FakeProcess.StoredValue = replacing ? "fixture-old" : null;
                        ISecureKeyStore store = mac ? CreateMacStore() : new LinuxSecretToolKeyStore();
                        Require(store.Has("fixture") == replacing, "Initial presence changed");
                        FakeProcess.ErrorOutput = "fixture-input";
                        FakeProcess.ExitStatus = failure == "nonzero" ? 9 : 0;
                        FakeProcess.FailureStage = failure == "start" ? "start" : null;
                        FakeProcess.Completes = failure != "timeout";
                        int attempts = FakeProcess.All.Count;
                        RequireSaveRefused(store);
                        Require(mac ? nativeWrites == 1 : FakeProcess.All.Count == attempts + 1, "No write attempt observed");
                        FakeProcess.ExitStatus = 0;
                        FakeProcess.FailureStage = null;
                        FakeProcess.Completes = true;
                        Require(store.Has("fixture") == replacing, "Failed save changed presence");
                        Require(FakeProcess.StoredValue == (replacing ? "fixture-old" : null), "Failed save replaced stored value");
                        Require(FakeProcess.All.TrueForAll(p => p.Disposed && p.StreamsDisposed && !p.Running), "Failed save retained owned resources");
                    });
                Check((mac ? "mac" : "linux") + (replacing ? " replacement" : " initial save") + " confirms success", () =>
                {
                    FakeProcess.TrackStoredValue = true;
                    FakeProcess.StoredValue = replacing ? "fixture-old" : null;
                    ISecureKeyStore store = mac ? CreateMacStore() : new LinuxSecretToolKeyStore();
                    store.Set("fixture", "fixture-input");
                    Require(store.TryGet("fixture", out string value) && value == "fixture-input", "Successful save did not persist entered value");
                    store.Set("fixture", "");
                    Require(!store.Has("fixture"), "Empty save no longer deletes stored value");
                });
            }
        }
        Console.WriteLine("RESULT: " + (checks - failures) + "/" + checks + " passed");
        return failures == 0 ? 0 : 1;
    }

    private static void Check(string name, Action action)
    {
        checks++;
        nativeWrites = 0;
        FakeProcess.All.Clear();
        FakeProcess.Completes = true;
        FakeProcess.ExitStatus = 0;
        FakeProcess.Output = "fixture-value\n";
        FakeProcess.ForbidSynchronousRead = false;
        FakeProcess.PendingReads = false;
        FakeProcess.PendingWrite = false;
        FakeProcess.FailureStage = null;
        FakeProcess.TrackStoredValue = false;
        FakeProcess.StoredValue = null;
        FakeProcess.ErrorOutput = "";
        try
        {
            action();
            Console.WriteLine("PASS: " + name);
        }
        catch (Exception ex)
        {
            failures++;
            Console.Error.WriteLine("FAIL: " + name + " -- " + ex);
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private static int nativeWrites;

    private static MacKeychainKeyStore CreateMacStore() =>
        new(
            null,
            null,
            (_, _, _, _, _, _, _, _) => throw new InvalidOperationException("Unexpected native Keychain lookup in process fixture"),
            (service, account, data) =>
            {
                nativeWrites++;
                if (FakeProcess.FailureStage == "start")
                    throw new InvalidOperationException("fixture backend failure");
                if (!FakeProcess.Completes)
                    return -128;
                if (FakeProcess.ExitStatus == 0)
                    FakeProcess.StoredValue = Encoding.UTF8.GetString(data);
                return FakeProcess.ExitStatus;
            }
        );

    private static void CheckLookupRefusal(ISecureKeyStore store)
    {
        FakeProcess.ExitStatus = 9;
        FakeProcess.ErrorOutput = "fixture backend diagnostic";
        try
        {
            store.TryGet("fixture", out _);
        }
        catch (InvalidOperationException error) when (error.Message.StartsWith(LookupFailure, StringComparison.Ordinal))
        {
            Require(!error.Message.Contains(FakeProcess.ErrorOutput) && error.InnerException == null, "Lookup failure exposed process details");
            Require(FakeProcess.All[^1].Disposed && FakeProcess.All[^1].StreamsDisposed, "Failed lookup retained owned resources");
            return;
        }
        throw new InvalidOperationException("Unconfirmed lookup returned a credential result");
    }

    private static void RequireSaveRefused(ISecureKeyStore store)
    {
        try
        {
            store.Set("fixture", "fixture-input");
        }
        catch (InvalidOperationException error)
        {
            Require(error.Message.StartsWith(StorageFailure, StringComparison.Ordinal), "Save failure was not sanitized");
            Require(!error.Message.Contains("fixture") && error.InnerException == null, "Save failure exposed input or process details");
            return;
        }
        throw new InvalidOperationException("Unconfirmed save returned success");
    }
}

// Only the OS process boundary is modeled. Both complete key-store sources execute.
namespace System.Diagnostics
{
    internal sealed class ProcessStartInfo
    {
        public ProcessStartInfo() { }

        public ProcessStartInfo(string fileName)
        {
            FileName = fileName;
        }

        public string FileName { get; set; }
        public bool UseShellExecute { get; set; }
        public bool CreateNoWindow { get; set; }
        public bool RedirectStandardOutput { get; set; }
        public bool RedirectStandardError { get; set; }
        public bool RedirectStandardInput { get; set; }
        public List<string> ArgumentList { get; } = new();
    }

    internal sealed class Process : IDisposable
    {
        public static readonly List<Process> All = new();
        public static bool Completes;
        public static bool ForbidSynchronousRead;
        public static bool PendingReads;
        public static bool PendingWrite;
        public static string FailureStage;
        public static int ExitStatus;
        public static string Output;
        public static string ErrorOutput;
        public static bool TrackStoredValue;
        public static string StoredValue;
        public ProcessStartInfo StartInfo { get; set; }
        public bool Running;
        public bool Disposed;
        public int Kills;
        public int AsyncReads;
        public readonly List<Task> IO = new();
        private readonly List<Reader> readers = new();
        private Writer writer;
        public string InputValue => writer?.Value.ToString();
        public bool StreamsDisposed => readers.TrueForAll(reader => reader.Closed) && (writer == null || writer.Closed && writer.Pipe.Closed);
        public StreamWriter StandardInput => writer ??= new Writer(this);
        public StreamReader StandardOutput => GetReader(TrackStoredValue ? StoredValue ?? "" : Output);
        public StreamReader StandardError => FailureStage == "getter" ? throw new IOException("fixture getter failure") : GetReader(ErrorOutput);
        public bool HasExited => !Running;
        public int ExitCode => Running ? throw new InvalidOperationException("Process has not exited") : ExitStatus;

        public bool Start()
        {
            All.Add(this);
            if (FailureStage == "start")
                throw new IOException("fixture start failure");
            Running = true;
            return true;
        }

        public static Process Start(ProcessStartInfo info)
        {
            var p = new Process { StartInfo = info };
            p.Start();
            return p;
        }

        public bool WaitForExit(int timeout)
        {
            if (Completes || Kills != 0)
            {
                Running = false;
                if (TrackStoredValue && Completes && ExitStatus == 0)
                {
                    if (StartInfo.ArgumentList.Contains("store"))
                        StoredValue = InputValue;
                    if (StartInfo.ArgumentList.Contains("clear") || StartInfo.ArgumentList.Contains("delete-generic-password"))
                        StoredValue = null;
                }
            }
            return !Running;
        }

        public void Kill()
        {
            Kills++;
            Running = false;
        }

        public void Dispose()
        {
            Disposed = true;
        }

        private Reader GetReader(string value)
        {
            var reader = new Reader(this, value);
            readers.Add(reader);
            return reader;
        }

        private sealed class Reader : StreamReader
        {
            private readonly Process owner;
            private readonly string value;
            private readonly TaskCompletionSource<string> pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public bool Closed;

            public Reader(Process owner, string value)
                : base(new MemoryStream(Encoding.UTF8.GetBytes(value)))
            {
                this.owner = owner;
                this.value = value;
            }

            public override string ReadToEnd()
            {
                if (ForbidSynchronousRead)
                    throw new IOException("Synchronous pipe read would block before the timeout");
                return value;
            }

            public override Task<string> ReadToEndAsync()
            {
                owner.AsyncReads++;
                if (FailureStage == "read")
                    throw new IOException("fixture read failure");
                var task = PendingReads ? pending.Task : Task.FromResult(value);
                owner.IO.Add(task);
                return task;
            }

            protected override void Dispose(bool disposing)
            {
                Closed = true;
                if (PendingReads)
                    pending.TrySetException(new IOException("fixture read pipe closed"));
                base.Dispose(disposing);
                if (FailureStage == "dispose")
                    throw new IOException("fixture reader disposal failure");
            }
        }

        private sealed class Writer : StreamWriter
        {
            private readonly Process owner;
            private readonly TaskCompletionSource<bool> pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public readonly StringBuilder Value = new();
            public readonly PipeStream Pipe;
            public bool Closed;

            public Writer(Process owner)
                : this(owner, new PipeStream()) { }

            private Writer(Process owner, PipeStream pipe)
                : base(pipe)
            {
                this.owner = owner;
                Pipe = pipe;
                pipe.OnClose = () =>
                {
                    if (PendingWrite)
                        pending.TrySetException(new IOException("fixture write pipe closed"));
                };
            }

            public override void Write(string value)
            {
                Value.Append(value);
            }

            public override Task WriteAsync(string value)
            {
                Value.Append(value);
                var task =
                    FailureStage == "write" ? Task.FromException(new IOException("fixture write failure"))
                    : PendingWrite ? pending.Task
                    : Task.CompletedTask;
                owner.IO.Add(task);
                return task;
            }

            public override Task FlushAsync() => Task.CompletedTask;

            protected override void Dispose(bool disposing)
            {
                Closed = true;
                base.Dispose(disposing);
            }
        }

        private sealed class PipeStream : MemoryStream
        {
            public bool Closed;
            public Action OnClose;

            protected override void Dispose(bool disposing)
            {
                Closed = true;
                OnClose?.Invoke();
                base.Dispose(disposing);
            }
        }
    }
}
