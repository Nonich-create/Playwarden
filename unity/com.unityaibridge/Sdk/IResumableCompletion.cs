#nullable enable

using Newtonsoft.Json.Linq;

namespace UnityAiBridge.Sdk
{
    /// <summary>
    /// Finishes an operation that outlives the tool method, such as a compilation.
    /// </summary>
    /// <remarks>
    /// The bridge creates the object again after every domain reload, so it must keep nothing in its fields:
    /// all it needs is in <c>state</c>.
    /// </remarks>
    public interface IResumableCompletion
    {
        /// <summary>Polled on the main thread. Returns false while the operation is still going on.</summary>
        bool TryComplete(ToolContext ctx, JObject state, out ToolResult? result);

        /// <summary>
        /// Called once when the agent cancels the operation, or when its time limit is over and
        /// <see cref="TryComplete"/> has just returned false. Stop here what still goes on and free what the operation holds:
        /// nobody asks the completion again. What was already done is not rolled back: a <see cref="ToolException"/> thrown here
        /// after the stop is not a failure, its message tells the agent what stays.
        /// </summary>
        void Cancel(JObject state);
    }
}
