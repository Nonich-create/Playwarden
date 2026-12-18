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

        /// <summary>Called when the agent cancels the operation.</summary>
        void Cancel(JObject state);
    }
}
