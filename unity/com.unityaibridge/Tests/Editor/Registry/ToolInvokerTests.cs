using System;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityAiBridge.Editor.Registry;
using UnityAiBridge.Editor.Security;
using UnityAiBridge.Protocol;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace UnityAiBridge.Editor.Tests.Registry
{
    public class ToolInvokerTests
    {
        private const string PrefsKey = "UnityAiBridge.tests.invoker";

        private AccessPolicy _policy;

        [SetUp]
        public void SetUp()
        {
            EditorPrefs.DeleteKey(PrefsKey);
            _policy = new AccessPolicy(PrefsKey);
            ToolServices.Register<IGreeter>(new Greeter());
        }

        [TearDown]
        public void TearDown()
        {
            ToolServices.Unregister(typeof(IGreeter));
            EditorPrefs.DeleteKey(PrefsKey);
        }

        [Test]
        public async Task Synchronous_tool_returning_a_dto_is_called()
        {
            var message = await Run(nameof(Methods.Add), new JObject { ["a"] = 2, ["b"] = 3 });

            AssertJson(message, "{'sum':5,'at':{'x':1.0,'y':2.0,'z':3.0},'shape':'Second'}");
            Assert.That(message.RequestId, Is.EqualTo("r1"));
            Assert.That(message.Ok, Is.True);
            Assert.That(message.Images, Is.Null);
        }

        [Test]
        public async Task Asynchronous_tool_continues_on_the_main_thread()
        {
            var message = await Run(nameof(Methods.AddLater), new JObject { ["a"] = 2, ["b"] = 3 });

            AssertJson(message, $"{{'sum':5,'thread':{Thread.CurrentThread.ManagedThreadId}}}");
        }

        [Test]
        public async Task Service_context_and_token_are_injected()
        {
            using var source = new CancellationTokenSource();
            var progress = "";
            var context = ToolTestHelper.Context(source.Token, (value, text) => progress += $"{text} {value};");

            var message = await Run(nameof(Methods.Greet), new JObject { ["name"] = "Ann" }, context: context);

            AssertJson(message, "{'text':'Hello, Ann','requestId':'r1','cancellable':true}");
            Assert.That(progress, Is.EqualTo("greeting 1;"));
        }

        [Test]
        public async Task Image_is_returned_as_base64()
        {
            var message = await Run(nameof(Methods.Picture), null);

            Assert.That(message.Images.Single().MimeType, Is.EqualTo("image/png"));
            Assert.That(message.Images.Single().Base64, Is.EqualTo("AQID"));
            AssertJson(message, "{'width':1}");
        }

        [TestCase(nameof(Methods.Refuse))]
        [TestCase(nameof(Methods.RefuseLater))]
        public async Task Tool_exception_keeps_its_code_and_hint(string method)
        {
            var message = await Run(method, null);

            Assert.That(message.Ok, Is.False);
            Assert.That(message.Error.Code, Is.EqualTo(ErrorCodes.ObjectNotFound));
            Assert.That(message.Error.Message, Is.EqualTo("No such tree"));
            Assert.That(message.Error.Hint, Is.EqualTo("Plant one"));
        }

        [Test]
        public async Task Unexpected_exception_goes_to_the_console_with_its_stack()
        {
            LogAssert.Expect(LogType.Error, new Regex(@"\[AI Bridge\] Tool 'Crash' failed, request r1\.(.|\n)*Methods\.Crash"));

            var message = await Run(nameof(Methods.Crash), null);

            Assert.That(message.Error.Code, Is.EqualTo(ErrorCodes.ToolFailed));
            Assert.That(message.Error.Message, Is.EqualTo("InvalidOperationException: boom"));
        }

        [Test]
        public async Task Returning_a_unity_object_fails_with_advice()
        {
            LogAssert.Expect(LogType.Error, new Regex("Tool 'LeakObject' failed"));

            var message = await Run(nameof(Methods.LeakObject), null);

            Assert.That(message.Error.Code, Is.EqualTo(ErrorCodes.ToolFailed));
            Assert.That(message.Error.Message, Does.Contain("Objects.GetId"));
        }

        [Test]
        public async Task Cancelled_tool_is_not_a_failed_one()
        {
            using var source = new CancellationTokenSource();
            source.Cancel();

            var message = await Run(nameof(Methods.Wait), null, context: ToolTestHelper.Context(source.Token));

            Assert.That(message.Error.Code, Is.EqualTo(ErrorCodes.Cancelled));
        }

        [Test]
        public void Forbidden_level_is_refused_before_the_call()
        {
            var attribute = new BridgeToolAttribute("build_all", "") { Access = AccessLevel.BuildExecution };
            var invoker = Invoker(nameof(Methods.Crash), attribute);

            var error = Assert.Throws<ToolException>(() => invoker.Prepare("build_all", null));

            Assert.That(error.Code, Is.EqualTo(ErrorCodes.AccessDenied));
            Assert.That(error.Message, Does.Contain("'BuildExecution'"));
            Assert.That(error.Hint, Does.Contain("Preferences > AI Bridge > BuildExecution"));
        }

        [Test]
        public void Tool_turned_off_while_waiting_is_not_called()
        {
            var invoker = Invoker(nameof(Methods.Crash));
            var call = invoker.Prepare(nameof(Methods.Crash), null);
            _policy.SetTool(nameof(Methods.Crash), false);

            var task = invoker.InvokeAsync(call, ToolTestHelper.Context());

            Assert.That((task.Exception?.InnerException as ToolException)?.Code, Is.EqualTo(ErrorCodes.AccessDenied));
        }

        [Test]
        public void Play_mode_tool_is_refused_in_edit_mode()
        {
            var attribute = new BridgeToolAttribute("jump", "") { Modes = ToolModes.Play };
            var invoker = Invoker(nameof(Methods.Crash), attribute);

            var task = invoker.InvokeAsync(invoker.Prepare("jump", null), ToolTestHelper.Context());

            var error = (ToolException)task.Exception?.InnerException;
            Assert.That(error?.Code, Is.EqualTo(ErrorCodes.WrongEditorState));
            Assert.That(error?.Hint, Does.Contain("enter_play_mode"));
        }

        [TestCase(ToolModes.Edit, true, false)]
        [TestCase(ToolModes.Edit, false, true)]
        [TestCase(ToolModes.Play, true, true)]
        [TestCase(ToolModes.Any, true, true)]
        [TestCase(ToolModes.Any, false, true)]
        public void Mode_is_checked(ToolModes modes, bool isPlaying, bool allowed)
        {
            var attribute = new BridgeToolAttribute("tool", "") { Modes = modes };
            var tool = ToolTestHelper.Tool(typeof(Methods), nameof(Methods.Crash), attribute);

            Assert.That(() => ToolInvoker.CheckMode(tool, isPlaying), allowed ? Throws.Nothing : Throws.TypeOf<ToolException>());
        }

        [Test]
        public void Unknown_tool_is_refused_with_a_similar_name()
        {
            var invoker = Invoker(nameof(Methods.Crash), new BridgeToolAttribute("get_components", ""));

            var error = Assert.Throws<ToolException>(() => invoker.Prepare("get_component", null));

            Assert.That(error.Code, Is.EqualTo(ErrorCodes.InvalidArguments));
            Assert.That(error.Hint, Is.EqualTo("Did you mean 'get_components'?"));
        }

        [TestCase(AccessLevel.ReadOnly, false, false)]
        [TestCase(AccessLevel.SceneWrite, false, true)]
        [TestCase(AccessLevel.SceneWrite, true, false)]
        [TestCase(AccessLevel.AssetWrite, true, true)]
        public void Scene_changes_in_play_mode_are_not_persistent(AccessLevel access, bool playMode, bool persistent)
        {
            var attribute = new BridgeToolAttribute("tool", "") { Access = access };
            var tool = ToolTestHelper.Tool(typeof(Methods), nameof(Methods.Crash), attribute);

            var message = ResultMessages.Success("r1", tool.Access, tool.UsesUndo, playMode, ToolResult.Ok());

            Assert.That(message.PlayMode, Is.EqualTo(playMode));
            Assert.That(message.Persistent, Is.EqualTo(persistent));
            Assert.That(message.Data, Is.Null);
        }

        [Test]
        public void Completion_is_passed_through_to_the_runner()
        {
            var state = new { Scene = "Main" };

            var completion = ToolResult.CompleteWhen<Completion>(state, TimeSpan.FromSeconds(5)).Completion;

            Assert.That(completion.Type, Is.EqualTo(typeof(Completion)));
            Assert.That(completion.State, Is.SameAs(state));
            Assert.That(completion.Timeout, Is.EqualTo(TimeSpan.FromSeconds(5)));
            Assert.Throws<ArgumentException>(() => ToolResult.CompleteWhen<BadCompletion>(state, TimeSpan.FromSeconds(5)));
            Assert.Throws<ArgumentOutOfRangeException>(() => ToolResult.CompleteWhen<Completion>(state, TimeSpan.Zero));
        }

        [Test]
        public void Sdk_error_codes_are_those_of_the_protocol()
        {
            foreach (var code in typeof(ToolErrorCodes).GetFields())
            {
                Assert.That(
                    typeof(ErrorCodes).GetField(code.Name)?.GetRawConstantValue(),
                    Is.EqualTo(code.GetRawConstantValue()), code.Name);
            }
        }

        private ToolInvoker Invoker(string method, BridgeToolAttribute attribute = null)
        {
            return new ToolInvoker(
                ToolRegistry.Build(new[] { ToolTestHelper.Candidate(typeof(Methods), method, attribute) }), _policy);
        }

        // The way the dispatcher is meant to use the invoker.
        private async Task<ResultMessage> Run(string method, JObject args, ToolContext context = null)
        {
            context ??= ToolTestHelper.Context();
            try
            {
                var invoker = Invoker(method);
                var call = invoker.Prepare(method, args);
                var result = await invoker.InvokeAsync(call, context);
                return ResultMessages.Success(context.RequestId, call.Tool.Access, call.Tool.UsesUndo, false, result);
            }
            catch (Exception e)
            {
                return ResultMessages.Failure(context.RequestId, method, false, e, context.CancellationToken);
            }
        }

        private static void AssertJson(ResultMessage message, string expected)
        {
            Assert.That(message.Error, Is.Null, message.Error?.Message);
            Assert.That(message.Data?.ToString(Formatting.None), Is.EqualTo(JObject.Parse(expected).ToString(Formatting.None)));
        }

        private interface IGreeter
        {
            string Greet(string name);
        }

        private sealed class Greeter : IGreeter
        {
            public string Greet(string name) => $"Hello, {name}";
        }

        private enum Place
        {
            First,
            Second
        }

        private abstract class BadCompletion : IResumableCompletion
        {
            public abstract bool TryComplete(ToolContext ctx, JObject state, out ToolResult result);

            public abstract void Cancel(JObject state);
        }

        private sealed class Completion : IResumableCompletion
        {
            public bool TryComplete(ToolContext ctx, JObject state, out ToolResult result)
            {
                result = ToolResult.Ok();
                return true;
            }

            public void Cancel(JObject state)
            {
            }
        }

        private static class Methods
        {
            public static object Add(int a, int b) =>
                new { Sum = a + b, At = new Vector3(1, 2, 3), Shape = Place.Second, Nothing = (string)null };

            public static async Task<SumDto> AddLater(int a, int b)
            {
                var sum = await Task.Run(() => a + b);
                return new SumDto { Sum = sum, Thread = System.Threading.Thread.CurrentThread.ManagedThreadId };
            }

            public static ToolResult Greet(ToolContext context, IGreeter greeter, string name, CancellationToken token)
            {
                context.ReportProgress(1, "greeting");
                return ToolResult.Ok(new { text = greeter.Greet(name), context.RequestId, Cancellable = token.CanBeCanceled });
            }

            public static ToolResult Picture() => ToolResult.Image(new byte[] { 1, 2, 3 }, new { Width = 1 });

            public static ToolResult Refuse() => throw new ToolException(ToolErrorCodes.ObjectNotFound, "No such tree", "Plant one");

            public static async Task<ToolResult> RefuseLater()
            {
                await Task.Yield();
                return Refuse();
            }

            public static ToolResult Crash() => throw new InvalidOperationException("boom");

            public static ToolResult LeakObject() => ToolResult.Ok(new { Camera = Texture2D.whiteTexture });

            public static async Task<ToolResult> Wait(CancellationToken token)
            {
                await Task.Delay(Timeout.Infinite, token);
                return ToolResult.Ok();
            }
        }

        private sealed class SumDto
        {
            public int Sum { get; set; }

            public int Thread { get; set; }
        }
    }
}
