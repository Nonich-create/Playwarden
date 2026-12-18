using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Sdk;

namespace UnityAiBridge.Editor.Tests.Journal
{
    /// <summary>
    /// A completion that tests steer through static fields. It counts its attempts in the state,
    /// as a real one keeps its notes there.
    /// </summary>
    public sealed class GateCompletion : IResumableCompletion
    {
        public GateCompletion()
        {
            Instances++;
        }

        /// <summary>The operation is done.</summary>
        public static bool Open { get; set; }

        /// <summary>Runs in every attempt, for example to change the scene or to fail.</summary>
        public static Action OnAttempt { get; set; }

        /// <summary>Runs when the operation is cancelled.</summary>
        public static Action OnCancel { get; set; }

        /// <summary>The labels of the cancelled operations.</summary>
        public static List<string> Cancelled { get; private set; } = new List<string>();

        public static int Instances { get; private set; }

        public static int Attempts { get; private set; }

        public static void Reset()
        {
            Open = false;
            OnAttempt = null;
            OnCancel = null;
            Cancelled = new List<string>();
            Instances = 0;
            Attempts = 0;
        }

        public bool TryComplete(ToolContext ctx, JObject state, out ToolResult result)
        {
            Attempts++;
            state["attempts"] = ((int?)state["attempts"] ?? 0) + 1;
            OnAttempt?.Invoke();
            result = Open
                ? ToolResult.Ok(new { Label = (string)state["label"], Attempts = (int)state["attempts"], Request = ctx.RequestId })
                : null;
            return Open;
        }

        public void Cancel(JObject state)
        {
            Cancelled.Add((string)state["label"]);
            OnCancel?.Invoke();
        }
    }
}
