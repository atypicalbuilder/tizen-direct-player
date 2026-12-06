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
            PostDeferred(action);
        }

        /// Always queues onto the Ecore/NUI main loop (never executes inline even when already on the main thread).
        /// Used for coalesced repaints, VideoChanged callbacks (preventing re-entrant Paint), and deferred native disposes.
        public void PostDeferred(Action action)
        {
            if (action == null)
                return;
            context.Post(InvokePosted, action);
        }

        private static readonly SendOrPostCallback InvokePosted = state =>
        {
            var action = (Action)state;
            if (Hold != null && Hold())
            {
                held.Enqueue(action);
                return;
            }
            Run(action);
        };

        private static void Run(Action action)
        {
            if (!LaunchProfile.Recording)
            {
                action();
                return;
            }
            LaunchProfile.Timed("post " + action.Method.DeclaringType?.Name + "." + action.Method.Name, action);
        }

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
