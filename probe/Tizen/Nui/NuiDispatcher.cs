#if USE_NUI
using System;
using System.Collections.Generic;
using System.Threading;
using Ru7100.Core.Ui;
using Tizen.Applications;

namespace Ru7100.TvUi
{
    /// Posts work onto the Tizen.NUI main loop (Ecore-backed TizenSynchronizationContext).
    internal sealed class NuiDispatcher : IUiDispatcher
    {
        public static Func<bool> Hold;
        private static readonly Queue<Action> held = new Queue<Action>();

        private readonly int mainThreadId;
        private readonly SynchronizationContext context;

        public NuiDispatcher()
        {
            TizenSynchronizationContext.Initialize();
            mainThreadId = Environment.CurrentManagedThreadId;
            context = SynchronizationContext.Current ?? new TizenSynchronizationContext();
        }

        public bool IsMainThread => Environment.CurrentManagedThreadId == mainThreadId;

        public void Post(Action action)
        {
            if (action == null)
                return;
            if (IsMainThread)
            {
                if (Hold != null && Hold())
                {
                    held.Enqueue(action);
                    return;
                }
                Run(action);
                return;
            }
            context.Post(_ =>
            {
                if (Hold != null && Hold())
                {
                    held.Enqueue(action);
                    return;
                }
                Run(action);
            }, null);
        }

        private static void Run(Action action) =>
            LaunchProfile.Timed("post " + action.Method.DeclaringType?.Name + "." + action.Method.Name, action);

        public static void DrainHeld()
        {
            if (held.Count == 0 || (Hold != null && Hold()))
                return;
            while (held.Count > 0)
                Run(held.Dequeue());
        }
    }
}
#endif
