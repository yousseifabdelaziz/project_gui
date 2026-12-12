using System.Collections.Concurrent;

namespace Chat.Cli;

public sealed class InputInterruptException : Exception;
public sealed class InputEndException : Exception;

/// <summary>
/// Small line editor so asynchronous events can be printed without losing
/// text the user has already typed.  Keys are read on a background thread so
/// the session can still notice a disconnect while waiting for input.
/// </summary>
public sealed class RawLineReader : IDisposable
{
    private readonly ConsoleOutput _console;
    private readonly CancellationTokenSource _stop = new();
    private readonly BlockingCollection<ConsoleKeyInfo> _keys = new(256);
    private readonly Thread _reader;
    private readonly bool _originalTreatControlC;

    public RawLineReader(ConsoleOutput console)
    {
        _console = console;
        _originalTreatControlC = Console.TreatControlCAsInput;
        try
        {
            Console.TreatControlCAsInput = true;
        }
        catch (Exception)
        {
            // Some terminals do not support this; Ctrl+C will terminate.
        }

        _reader = new Thread(ReadKeys)
        {
            IsBackground = true,
            Name = "cli-keys",
        };
        _reader.Start();
    }

    public string ReadLine()
    {
        _console.BeginInput();
        try
        {
            while (true)
            {
                if (_stop.IsCancellationRequested)
                {
                    throw new InputEndException();
                }

                ConsoleKeyInfo key;
                try
                {
                    if (!_keys.TryTake(out key, 100))
                    {
                        if (_keys.IsCompleted)
                        {
                            throw new InputEndException();
                        }
                        continue;
                    }
                }
                catch (InvalidOperationException)
                {
                    // The reader thread ended and the queue is completed.
                    throw new InputEndException();
                }

                if (key.Key == ConsoleKey.Enter)
                {
                    return _console.SubmitLine();
                }
                if (key.Key == ConsoleKey.C &&
                    (key.Modifiers & ConsoleModifiers.Control) != 0)
                {
                    throw new InputInterruptException();
                }
                if (key.Key == ConsoleKey.D &&
                    (key.Modifiers & ConsoleModifiers.Control) != 0 &&
                    key.KeyChar == '\u0004')
                {
                    throw new InputEndException();
                }
                if (key.Key == ConsoleKey.Backspace)
                {
                    _console.Backspace();
                    continue;
                }
                if (key.Key == ConsoleKey.Tab)
                {
                    continue;
                }
                if (key.KeyChar >= ' ' && key.KeyChar != '\u007f')
                {
                    _console.Append(key.KeyChar.ToString());
                }
            }
        }
        finally
        {
            _console.CancelInput();
        }
    }

    private void ReadKeys()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var key = Console.ReadKey(intercept: true);
                if (!_keys.TryAdd(key))
                {
                    // The UI is not consuming keys; drop the oldest so the
                    // newest input is still seen.
                    _keys.TryTake(out _);
                    _keys.TryAdd(key);
                }
            }
        }
        catch (Exception)
        {
            // ReadKey is unavailable or the console disappeared.  The main
            // loop sees the closed queue as end-of-input.
        }
        finally
        {
            _keys.CompleteAdding();
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        try
        {
            Console.TreatControlCAsInput = _originalTreatControlC;
        }
        catch (Exception)
        {
            // Best effort.
        }
    }
}
