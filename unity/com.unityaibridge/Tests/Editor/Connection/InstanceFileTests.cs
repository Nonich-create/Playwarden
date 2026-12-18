using System.IO;
using System.Linq;
using System.Threading;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityAiBridge.Editor.Connection;
using UnityAiBridge.Protocol;

namespace UnityAiBridge.Editor.Tests.Connection
{
    public class InstanceFileTests
    {
        private string _directory;
        private string _path;
        private InstanceFile _file;

        [SetUp]
        public void SetUp()
        {
            _directory = Path.Combine(Path.GetTempPath(), "UnityAiBridge.tests", Path.GetRandomFileName());
            _path = Path.Combine(_directory, "abc.json");
            _file = new InstanceFile(_directory, "abc");
        }

        [TearDown]
        public void TearDown()
        {
            Directory.Delete(_directory, true);
        }

        [Test]
        public void File_has_the_agreed_fields()
        {
            _file.Write(Info(5000));

            Assert.That(JToken.DeepEquals(JObject.Parse(File.ReadAllText(_path)), JObject.Parse(
                "{'instanceId':'abc','projectPath':'C:/Проект','unityVersion':'6000.3.10f1','pid':7,'port':5000,'token':'t','state':'Ready'}")));
        }

        [Test]
        public void File_is_replaced_and_leaves_nothing_behind()
        {
            _file.Write(Info(5000));
            _file.Write(Info(5001));

            Assert.That(InstanceInfo.FromJson(File.ReadAllText(_path)).Port, Is.EqualTo(5001));
            Assert.That(Directory.GetFiles(_directory).Select(Path.GetFileName), Is.EqualTo(new[] { "abc.json" }));
        }

        [Test]
        public void File_is_replaced_after_a_reader_lets_it_go()
        {
            _file.Write(Info(5000));
            var reader = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using (new Timer(_ => reader.Dispose(), null, 60, Timeout.Infinite))
            {
                _file.Write(Info(5001));
            }

            Assert.That(InstanceInfo.FromJson(File.ReadAllText(_path)).Port, Is.EqualTo(5001));
        }

        [Test]
        public void File_is_deleted()
        {
            _file.Write(Info(5000));

            _file.Delete();
            _file.Delete();

            Assert.That(Directory.GetFiles(_directory), Is.Empty);
        }

        private static InstanceInfo Info(int port)
        {
            return new InstanceInfo
            {
                InstanceId = "abc",
                ProjectPath = "C:/Проект",
                UnityVersion = "6000.3.10f1",
                Pid = 7,
                Port = port,
                Token = "t",
                State = EditorState.Ready
            };
        }
    }
}
