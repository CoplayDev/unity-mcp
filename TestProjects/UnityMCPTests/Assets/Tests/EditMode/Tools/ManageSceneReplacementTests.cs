using System;
using System.IO;
using MCPForUnity.Editor.Tools;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace MCPForUnity.Tests.EditMode.Tools
{
    [TestFixture]
    public class ManageSceneReplacementTests
    {
        private Scene _previous;
        private bool _restoreRunnerScene;
        private Scene _clean;
        private Scene _dirty;
        private string _folder;
        private string TargetPath => _folder + "/Target.unity";

        [SetUp]
        public void SetUp()
        {
            _previous = SceneManager.GetActiveScene();
            // UTF starts a clean untitled scene, either alone or alongside the saved
            // project. Unity won't allow another additive scene until it has a path.
            bool blankRunner = string.IsNullOrEmpty(_previous.path);
            _restoreRunnerScene = blankRunner && SceneManager.sceneCount > 1;
            if (blankRunner && (!Application.isBatchMode || _previous.isDirty ||
                (_restoreRunnerScene && _previous.rootCount != 0)))
                Assert.Ignore("Requires a saved scene or the unmodified batch test runner scene.");

            string name = "SceneReplacement_" + Guid.NewGuid().ToString("N");
            _folder = "Assets/" + name;
            AssetDatabase.CreateFolder("Assets", name);
            _clean = _restoreRunnerScene
                ? _previous
                : EditorSceneManager.NewScene(NewSceneSetup.EmptyScene,
                    blankRunner ? NewSceneMode.Single : NewSceneMode.Additive);
            Assert.IsTrue(EditorSceneManager.SaveScene(_clean, _folder + "/Clean.unity"));
            Assert.IsTrue(EditorSceneManager.SaveScene(_clean, TargetPath, saveAsCopy: true));
            Activate(_clean);
            _dirty = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
        }

        private static void Activate(Scene scene)
        {
            if (SceneManager.GetActiveScene() != scene)
                SceneManager.SetActiveScene(scene);
            Assert.AreEqual(scene, SceneManager.GetActiveScene());
        }

        [TearDown]
        public void TearDown()
        {
            if (!_restoreRunnerScene && _previous.IsValid() && _previous.isLoaded)
                SceneManager.SetActiveScene(_previous);
            foreach (var scene in new[] { SceneManager.GetSceneByPath(TargetPath), _dirty })
            {
                if (scene.IsValid() && scene.isLoaded)
                    EditorSceneManager.CloseScene(scene, removeScene: true);
            }
            if (_clean.IsValid() && _clean.isLoaded)
            {
                if (SceneManager.sceneCount == 1)
                    EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                else
                    EditorSceneManager.CloseScene(_clean, removeScene: true);
            }
            if (_restoreRunnerScene)
                Activate(EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive));
            AssetDatabase.DeleteAsset(_folder);
        }

        [TestCase("create", false, false)]
        [TestCase("create", true, true)]
        [TestCase("create", true, false)]
        [TestCase("template", false, false)]
        [TestCase("template", true, true)]
        [TestCase("load", true, true)]
        [TestCase("load", true, false)]
        [TestCase("index", true, false)]
        public void SingleMode_RefusesUnsavedChanges(string operation, bool saved, bool active)
        {
            string path = _folder + "/Source.unity";
            if (saved)
                Assert.IsTrue(EditorSceneManager.SaveScene(_dirty, path));
            var marker = new GameObject("Unsaved marker");
            SceneManager.MoveGameObjectToScene(marker, _dirty);
            EditorSceneManager.MarkSceneDirty(_dirty);
            Assert.IsTrue(EditorSceneManager.SaveScene(_clean));
            Activate(active ? _dirty : _clean);
            var expectedActive = SceneManager.GetActiveScene();
            Assert.IsTrue(_dirty.isDirty);
            Assert.IsFalse(_clean.isDirty);
            int count = SceneManager.sceneCount;

            var command = new JObject { ["action"] = "create", ["name"] = "New", ["path"] = _folder + "/NewFolder" };
            if (operation == "template")
                command["template"] = "empty";
            if (operation == "load" || operation == "index")
                command = LoadCommand(operation == "index", false);

            var reply = Execute(command);
            Assert.IsFalse(reply.Value<bool>("success"), reply.ToString());
            Assert.AreEqual("unsaved_scenes", reply["data"]?["reason"]?.ToString());
            StringAssert.Contains(saved ? path : "Untitled", reply["data"]?["dirtyScenes"]?.ToString());
            Assert.AreEqual(count, SceneManager.sceneCount);
            Assert.AreEqual(expectedActive, SceneManager.GetActiveScene());
            Assert.IsTrue(marker != null && marker.scene == _dirty && _dirty.isLoaded && _dirty.isDirty);
            Assert.AreEqual(saved ? path : "", _dirty.path);
            Assert.IsFalse(Directory.Exists(_folder + "/NewFolder"));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void Create_NestedName_CreatesParentBeforeReplacingScene(bool useTemplate)
        {
            // Only exercise a successful single-mode replacement in our own batch scenes.
            if (!Application.isBatchMode || _restoreRunnerScene || SceneManager.sceneCount != 2)
                Assert.Ignore("Requires an isolated batch test project.");
            Assert.IsTrue(EditorSceneManager.CloseScene(_dirty, removeScene: true));
            var request = new JObject { ["action"] = "create", ["path"] = _folder, ["name"] = "Nested/Lab" };
            if (useTemplate)
                request["template"] = "empty";

            var reply = Execute(request);
            _clean = SceneManager.GetActiveScene();
            Assert.IsTrue(reply.Value<bool>("success"), reply.ToString());
            Assert.AreEqual(_folder + "/Nested/Lab.unity", _clean.path);
            Assert.IsTrue(File.Exists(_clean.path));
        }

        [Test]
        public void Create_RejectsParentSegmentsBeforeCreatingFolders()
        {
            if (!Application.isBatchMode || _restoreRunnerScene || SceneManager.sceneCount != 2)
                Assert.Ignore("Requires an isolated batch test project.");
            Assert.IsTrue(EditorSceneManager.CloseScene(_dirty, removeScene: true));
            var reply = Execute(new JObject
            {
                ["action"] = "create", ["path"] = _folder + "/Sub", ["name"] = "../Lab"
            });
            Assert.IsFalse(reply.Value<bool>("success"), reply.ToString());
            Assert.AreEqual(_clean, SceneManager.GetActiveScene());
            Assert.IsFalse(Directory.Exists(_folder + "/Sub"));
        }

        [Test]
        public void Create_ReportsAllDirtyScenes()
        {
            string source = _folder + "/Source.unity";
            Assert.IsTrue(EditorSceneManager.SaveScene(_dirty, source));
            EditorSceneManager.MarkSceneDirty(_clean);
            EditorSceneManager.MarkSceneDirty(_dirty);
            var reply = Execute(new JObject { ["action"] = "create", ["name"] = "Blocked", ["path"] = _folder });
            Assert.IsFalse(reply.Value<bool>("success"), reply.ToString());
            var paths = reply["data"]["dirtyScenes"].ToObject<string[]>();
            CollectionAssert.Contains(paths, _clean.path);
            CollectionAssert.Contains(paths, source);
            Assert.IsTrue(_clean.isDirty && _dirty.isDirty);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void AdditiveLoad_KeepsUnsavedScene(bool byIndex)
        {
            Assert.IsTrue(EditorSceneManager.SaveScene(_dirty, _folder + "/Source.unity"));
            Activate(_dirty);
            var marker = new GameObject("Keep me");
            EditorSceneManager.MarkSceneDirty(_dirty);
            var reply = Execute(LoadCommand(byIndex, true));
            Assert.IsTrue(reply.Value<bool>("success"), reply.ToString());
            Assert.IsTrue(SceneManager.GetSceneByPath(TargetPath).isLoaded);
            Assert.IsTrue(marker != null && marker.scene == _dirty && _dirty.isLoaded && _dirty.isDirty);
        }

        private JObject LoadCommand(bool byIndex, bool additive)
        {
            var command = new JObject { ["action"] = "load", ["additive"] = additive };
            if (byIndex)
                command["buildIndex"] = 0;
            else
                command["path"] = TargetPath;
            return command;
        }

        private JObject Execute(JObject command)
        {
            if (command["buildIndex"] == null)
                return JObject.FromObject(ManageScene.HandleCommand(command));

            var previous = EditorBuildSettings.scenes;
            try
            {
                EditorBuildSettings.scenes = new[] { new EditorBuildSettingsScene(TargetPath, true) };
                return JObject.FromObject(ManageScene.HandleCommand(command));
            }
            finally
            {
                EditorBuildSettings.scenes = previous;
            }
        }
    }
}
