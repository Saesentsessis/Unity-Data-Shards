/*
┌────────────────────────────────────────────────────────────────────────────┐
│  Author: Saesentsessis (https://github.com/Saesentsessis)                  │
│  Repository: GitHub (https://github.com/Saesentsessis/Unity-Package-Template) │
│  Copyright (c) 2025–2026 Saesentsessis                                     │
│  Licensed under the MIT License.                                           │
│  See the LICENSE file in the project root for more information.            │
└────────────────────────────────────────────────────────────────────────────┘
*/
using System.IO;
using System.Linq;
using NUnit.Framework;
using Saesentsessis.Persistence.Installer.SimpleJSON;
using UnityEngine;

namespace Saesentsessis.Persistence.Installer.Tests
{
    public class ManifestInstallerTests
    {
        const string PackageIdTag = "PACKAGE_ID";
        const string PackageVersionTag = "PACKAGE_VERSION";
        const string FilesRoot = "Assets/Unity Data Shards Installer/Tests/Files";
        const string FilesCopyRoot = "Temp/Unity Data Shards Installer/Tests/Files";
        static string CorrectManifestPath => $"{FilesRoot}/Correct/correct_manifest.json";

        [SetUp]
        public void SetUp()
        {
            Debug.Log($"[{nameof(ManifestInstallerTests)}] SetUp");
            Directory.CreateDirectory(FilesCopyRoot);
        }

        [TearDown]
        public void TearDown()
        {
            Debug.Log($"[{nameof(ManifestInstallerTests)}] TearDown");

            // var files = Directory.GetFiles(FilesCopyRoot, "*.json", SearchOption.TopDirectoryOnly);
            // foreach (var file in files)
            //     File.Delete(file);
        }

        [Test]
        public void All()
        {
            var files = Directory.GetFiles(FilesRoot, "*.json", SearchOption.TopDirectoryOnly);
            var correctManifest = File.ReadAllText(CorrectManifestPath)
                .Replace(PackageVersionTag, Installer.Version)
                .Replace(PackageIdTag, Installer.PackageId);

            foreach (var file in files)
            {
                Debug.Log($"Found JSON file: {file}");

                // Copy the file
                var fileCopy = Path.Combine(FilesCopyRoot, Path.GetFileName(file));
                File.Copy(file, fileCopy, overwrite: true);

                // Arrange
                File.WriteAllText(fileCopy, File.ReadAllText(fileCopy)
                    .Replace(PackageVersionTag, Installer.Version)
                    .Replace(PackageIdTag, Installer.PackageId));

                // Act
                Installer.AddScopedRegistryIfNeeded(fileCopy);

                // Assert
                var modifiedManifest = File.ReadAllText(fileCopy);
                Assert.AreEqual(correctManifest, modifiedManifest, $"Modified manifest from {file} does not match the correct manifest.");
            }
        }

        // SCOPES stands for all scopes of this installer. Two registries with the same scope are an error for Unity, which then loads no packages at all
        [TestCase("{'name':'OpenUPM','url':'https://package.openupm.com','scopes':[SCOPES]}", null, TestName = "RegistryWithAnotherName_IsUsed")]
        [TestCase("{'name':'My mirror','url':'https://npm.example.com','scopes':[SCOPES]}", null, TestName = "ScopesOfAnotherRegistry_AreKept")]
        [TestCase("{'name':'OpenUPM','url':'https://package.openupm.com/','scopes':['com.other']}",
            "{'name':'OpenUPM','url':'https://package.openupm.com/','scopes':['com.other',SCOPES]}", TestName = "MissingScopes_AreAddedToOpenUpm")]
        [TestCase("{'name':'Other','url':'https://npm.example.com','scopes':['com.other']}",
            "{'name':'Other','url':'https://npm.example.com','scopes':['com.other']},{'name':'package.openupm.com','url':'https://package.openupm.com','scopes':[SCOPES]}",
            TestName = "OtherRegistry_IsKept")]
        public void ExistingRegistries(string registries, string expected)
        {
            var path = Path.Combine(FilesCopyRoot, "existing_registries.json");
            File.WriteAllText(path, "{\"dependencies\":{\"com.unity.ugui\":\"1.0.0\"},\"scopedRegistries\":[" + ToJson(registries) + "]}");

            // The second time changes nothing
            for (var i = 0; i < 2; i++)
            {
                Installer.AddScopedRegistryIfNeeded(path);

                var manifest = JSONNode.Parse(File.ReadAllText(path));
                Assert.AreEqual("[" + ToJson(expected ?? registries) + "]", manifest[Installer.ScopedRegistries].ToString());
                Assert.AreEqual(Installer.Version, manifest[Installer.Dependencies][Installer.PackageId].Value);
                Assert.AreEqual("1.0.0", manifest[Installer.Dependencies]["com.unity.ugui"].Value);
            }

            static string ToJson(string text)
            {
                return text.Replace("SCOPES", string.Join(",", Installer.PackageIds.Select(id => $"'{id}'"))).Replace('\'', '"');
            }
        }
    }
}
