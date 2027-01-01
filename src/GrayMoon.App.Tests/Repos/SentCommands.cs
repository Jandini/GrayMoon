using System.Diagnostics;
using GrayMoon.App.Data;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace GrayMoon.App.Tests.Repos;

/// <summary>The commands one DbContext sends to the database, from its creation until it is disposed.</summary>
internal sealed class SentCommands : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
{
    private readonly AppDbContext _of;
    private readonly IDisposable _all;
    private readonly List<IDisposable> _ends = [];
    private readonly List<string> _texts = [];

    public SentCommands(AppDbContext of)
    {
        _of = of;
        _all = DiagnosticListener.AllListeners.Subscribe(this);
    }

    /// <summary>Runs while a command is on its way.</summary>
    public Action<string>? OnSend { get; set; }

    public IReadOnlyList<string> Texts
    {
        get
        {
            lock (_texts)
                return [.. _texts];
        }
    }

    public void Forget()
    {
        lock (_texts)
            _texts.Clear();
    }

    public void OnNext(DiagnosticListener listener)
    {
        if (listener.Name == "Microsoft.EntityFrameworkCore")
            lock (_ends)
                _ends.Add(listener.Subscribe(this, name => name == RelationalEventId.CommandExecuting.Name));
    }

    public void OnNext(KeyValuePair<string, object?> sent)
    {
        if (sent.Value is not CommandEventData command || command.Context != _of)
            return;
        lock (_texts)
            _texts.Add(command.Command.CommandText);
        OnSend?.Invoke(command.Command.CommandText);
    }

    public void OnCompleted()
    {
    }

    public void OnError(Exception error)
    {
    }

    public void Dispose()
    {
        // Before the lock and not inside it: the runtime gives a new listener of any parallel test to OnNext under one lock for the
        // whole process, and this end takes that lock too. After it no listener arrives.
        _all.Dispose();
        lock (_ends)
            _ends.ForEach(end => end.Dispose());
    }
}
