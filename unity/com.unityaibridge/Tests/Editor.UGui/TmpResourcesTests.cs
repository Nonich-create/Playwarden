using System;
using System.Collections;
using System.Linq;
using NUnit.Framework;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UI;

namespace UnityAiBridge.Tools.UGui.Tests
{
    /// <summary>The project has no resources of TextMesh Pro at the start of every test here.</summary>
    public class TmpResourcesTests : UiTestBase
    {
        [SetUp]
        public void RemoveResources()
        {
            if (TmpResources.Settings() == null)
            {
                return;
            }

            if (!TmpTestResources.AreOwn)
            {
                Assert.Ignore("The resources belong to the project.");
            }

            AssetDatabase.DeleteAsset(TmpTestResources.Folder);
            TmpTestResources.AreOwn = false;
        }

        [TestCase("{'type': 'text', 'text': 'A'}")]
        [TestCase("{'type': 'button', 'text': 'A'}")]
        [TestCase("{'type': 'inputField'}")]
        [TestCase("{'type': 'dropdown'}")]
        public void Text_without_the_resources_is_refused_before_anything_is_created(string child)
        {
            var message = Refuse(
                "{'type': 'canvas', 'children': [{'type': 'panel', 'children': [" + child + "]}]}", ToolErrorCodes.TmpResourcesMissing, null, false, "Nothing was changed");

            Assert.That(message, Does.Contain("import_tmp_resources"));
            Assert.That(RootCount(), Is.Zero);
        }

        [Test]
        public void Screen_without_texts_needs_no_resources()
        {
            Build("{'type': 'canvas', 'name': 'UI', 'children': [{'type': 'button', 'name': 'A'}, {'type': 'toggle'}, {'type': 'slider'}, {'type': 'list'}]}");

            Assert.That(At<Button>("UI/A"), Is.Not.Null);
        }

        [Test]
        public void Wrong_description_is_told_before_the_missing_resources()
        {
            Refuse("{'type': 'canvas', 'children': [{'type': 'text', 'size': 'big'}]}", ToolErrorCodes.InvalidArguments, null, false, "'size' must be");
        }

        [UnityTest]
        public IEnumerator Import_waits_for_the_settings_and_can_be_undone()
        {
            TmpTestResources.AreOwn = true;
            Bridge.Enqueue("import", "import_tmp_resources");
            for (var end = DateTime.UtcNow.AddMinutes(3); Bridge.Results.Count == 0 && DateTime.UtcNow < end;)
            {
                Bridge.Update();
                yield return null;
            }

            var result = Bridge.Results.Single();
            Assert.That(result.Ok, Is.True, result.Error?.Message);
            Assert.That((string)result.Data["settings"], Is.EqualTo(TmpTestResources.Folder + "/Resources/TMP Settings.asset"));
            Assert.That((int)result.Data["createdCount"], Is.EqualTo(AssetDatabase.FindAssets("", new[] { TmpTestResources.Folder }).Distinct().Count() + 1));
            Assert.That(result.Data["replaced"], Is.Null);
            Assert.That(Resources.Load("TMP Settings"), Is.Not.Null);

            Ok("import_tmp_resources", new { }, out var again);
            Assert.That((bool)again["alreadyPresent"], Is.True);

            Revert("import");

            Assert.That(AssetDatabase.IsValidFolder(TmpTestResources.Folder), Is.False);
            Assert.That(System.IO.Directory.Exists(TmpTestResources.Folder), Is.False);
            TmpTestResources.AreOwn = false;
        }

        [Test]
        public void Contents_of_the_package_are_read_without_importing_it()
        {
            var paths = UnityPackageFile.ReadPaths(TmpResources.PackageFile());

            Assert.That(paths["3f5b5dff67a942289a9defa416b206f3"], Is.EqualTo("Assets/TextMesh Pro/Resources/TMP Settings.asset"));
            Assert.That(paths.Values, Is.All.StartsWith("Assets/TextMesh Pro"));
            Assert.That(paths.Count, Is.GreaterThan(40));
        }
    }
}
