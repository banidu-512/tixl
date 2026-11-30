#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace T3.Core.Output.Libera;

/// <summary>
/// The set of live controllers, keyed by stable id. This is the seam discovery plugs into: a
/// backend adds what it found, the laser driver resolves a plug to its controller, and teardown
/// disposes whatever is left. It deliberately does not know about USB, UDP or DAC libraries.
/// </summary>
public sealed class LaserControllerManager : IDisposable
{
    private readonly Dictionary<string, ILaserController> _controllers = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private int _disposed;

    public event Action<ILaserController>? ControllerAdded;
    public event Action<string>? ControllerRemoved;

    public bool TryAdd(ILaserController controller)
    {
        ArgumentNullException.ThrowIfNull(controller);
        if (Volatile.Read(ref _disposed) != 0)
            return false;

        lock (_gate)
        {
            if (!_controllers.TryAdd(controller.Id, controller))
                return false;
        }

        ControllerAdded?.Invoke(controller);
        return true;
    }

    public bool Remove(string id)
    {
        ILaserController? removed;
        lock (_gate)
        {
            if (!_controllers.Remove(id, out removed))
                return false;
        }

        ControllerRemoved?.Invoke(id);
        return true;
    }

    public bool TryGet(string id, out ILaserController? controller)
    {
        lock (_gate)
            return _controllers.TryGetValue(id, out controller);
    }

    public IReadOnlyList<ILaserController> Snapshot()
    {
        lock (_gate)
            return _controllers.Values.ToArray();
    }

    /// <summary>Stops and disposes every controller, then clears the registry.</summary>
    public void DisposeAll()
    {
        ILaserController[] controllers;
        lock (_gate)
        {
            controllers = _controllers.Values.ToArray();
            _controllers.Clear();
        }

        foreach (var controller in controllers)
        {
            try
            {
                controller.Stop();
            }
            catch
            {
                // A dead controller must not block the rest of the teardown.
            }

            try
            {
                controller.Dispose();
            }
            catch
            {
                // Same.
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        DisposeAll();
    }
}
