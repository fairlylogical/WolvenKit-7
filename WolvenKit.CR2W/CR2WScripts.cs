using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using WolvenKit.CR2W.JSON;
using WolvenKit.CR2W.Types;

namespace WolvenKit.CR2W
{
    public class CR2WScripts
    {
        public const int DumpClassname = 1;
        public const int DumpImports = 2;
        public CR2WScripts()
        {
        }

        public static CR2WFile LoadCR2WFile(string fullpath)
        {
            using (var fs = new FileStream(fullpath, FileMode.Open, FileAccess.Read))
            using (var reader = new BinaryReader(fs))
            {
                // read main cr2w
                var cr2w = new CR2WFile();
                var errcode = cr2w.Read(reader);
                return cr2w;
            }
        }

        public static void SaveCR2WFile(CR2WFile cr2w, string path)
        {
            using (var fs = new FileStream(path, FileMode.Create, FileAccess.ReadWrite))
            using (var writer = new BinaryWriter(fs))
            {
                cr2w.Write(writer);
            }
        }

        /// <summary>
        /// Exports every input .w2anims to JSON, merges the animation lists at the JSON level,
        /// then imports the merged JSON back to produce a new .w2anims file.
        /// The intermediate JSON files are written next to the output file in a
        /// sub-directory named "&lt;outputFilename&gt;_jsons" and are kept after the merge.
        /// </summary>
        public static bool MergeAnimationSets(
            string basePath,
            IEnumerable<string> additionalPaths,
            string outputPath)
        {
            var toolOptions = new CR2WJsonToolOptions();

            // JSON files live next to the output in "<name>_jsons/"
            string jsonDir = Path.Combine(
                Path.GetDirectoryName(outputPath),
                Path.GetFileName(outputPath) + "_jsons");
            Directory.CreateDirectory(jsonDir);

            // Step 1 – export base .w2anims to JSON
            string baseJsonPath = Path.Combine(jsonDir, "base.json");
            if (!CR2WJsonTool.ExportJSON(basePath, baseJsonPath, toolOptions))
                return false;

            var baseJson = JObject.Parse(File.ReadAllText(baseJsonPath));

            // Step 2 – for each additional file, export to JSON and merge into baseJson
            int mergeIndex = 0;
            foreach (var addPath in additionalPaths ?? Enumerable.Empty<string>())
            {
                if (!File.Exists(addPath)) continue;

                string addJsonPath = Path.Combine(jsonDir, $"add{mergeIndex}.json");
                if (!CR2WJsonTool.ExportJSON(addPath, addJsonPath, toolOptions))
                {
                    mergeIndex++;
                    continue;
                }

                var addJson = JObject.Parse(File.ReadAllText(addJsonPath));
                MergeAnimationSetsJSON(baseJson, addJson, $"_m{mergeIndex}_");
                mergeIndex++;
            }

            // Step 3 – write merged JSON, then import to produce the output .w2anims
            string mergedJsonPath = Path.Combine(jsonDir, "merged.json");
            File.WriteAllText(mergedJsonPath, baseJson.ToString(Formatting.Indented));

            return CR2WJsonTool.ImportJSON(mergedJsonPath, outputPath, toolOptions);
        }

        /// <summary>
        /// Merges animation chunks from addJson into baseJson at the JSON level.
        /// Each chunk key from the additional file is prefixed with <paramref name="prefix"/>
        /// to avoid collisions; all internal _reference values are remapped accordingly.
        /// </summary>
        private static void MergeAnimationSetsJSON(JObject baseJson, JObject addJson, string prefix)
        {
            var baseChunks = baseJson["_chunks"] as JObject;
            var addChunks  = addJson["_chunks"]  as JObject;
            if (baseChunks == null || addChunks == null) return;

            // Locate the CSkeletalAnimationSet chunk in each file
            var baseAnimSetProp = baseChunks.Properties()
                .FirstOrDefault(p => (p.Value as JObject)?["_type"]?.Value<string>() == "CSkeletalAnimationSet");
            var addAnimSetProp  = addChunks.Properties()
                .FirstOrDefault(p => (p.Value as JObject)?["_type"]?.Value<string>() == "CSkeletalAnimationSet");
            if (baseAnimSetProp == null || addAnimSetProp == null) return;

            var baseAnimations = baseAnimSetProp.Value["_vars"]?["animations"]?["_elements"] as JArray;
            var addAnimations  = addAnimSetProp.Value["_vars"]?["animations"]?["_elements"]  as JArray;
            if (baseAnimations == null || addAnimations == null) return;

            string addAnimSetKey  = addAnimSetProp.Name;
            string baseAnimSetKey = baseAnimSetProp.Name;

            // Build a remap table: old chunk key -> prefixed chunk key (skip the root animset chunk)
            var keyRemap = new Dictionary<string, string>();
            foreach (var prop in addChunks.Properties())
            {
                if (prop.Name == addAnimSetKey) continue;
                keyRemap[prop.Name] = prefix + prop.Name;
            }

            // Copy remapped chunks into baseChunks
            foreach (var kv in keyRemap)
            {
                var cloned = (JObject)addChunks[kv.Key].DeepClone();

                cloned["_key"] = kv.Value;

                // Remap _parentKey: if it pointed at the source animset root, redirect to the base root
                var parentKey = cloned["_parentKey"]?.Value<string>() ?? "";
                if (parentKey == addAnimSetKey)
                    cloned["_parentKey"] = baseAnimSetKey;
                else if (keyRemap.TryGetValue(parentKey, out var remappedParent))
                    cloned["_parentKey"] = remappedParent;

                RemapChunkReferences(cloned["_vars"], keyRemap);
                baseChunks[kv.Value] = cloned;
            }

            // Append ptr entries (with remapped _reference values) to the base animations array
            foreach (var animElement in addAnimations)
            {
                var cloned = animElement.DeepClone();
                RemapChunkReferences(cloned, keyRemap);
                baseAnimations.Add(cloned);
            }
        }

        /// <summary>
        /// Recursively walks a JToken tree and rewrites any "_reference" scalar value
        /// that appears in the keyRemap dictionary.
        /// </summary>
        private static void RemapChunkReferences(JToken token, Dictionary<string, string> keyRemap)
        {
            switch (token)
            {
                case JObject obj:
                    foreach (var prop in obj.Properties().ToList())
                    {
                        if (prop.Name == "_reference" && prop.Value is JObject refObj)
                        {
                            var refValue = refObj["_value"]?.Value<string>();
                            if (refValue != null && keyRemap.TryGetValue(refValue, out var remapped))
                                refObj["_value"] = remapped;
                        }
                        else
                        {
                            RemapChunkReferences(prop.Value, keyRemap);
                        }
                    }
                    break;
                case JArray arr:
                    foreach (var item in arr)
                        RemapChunkReferences(item, keyRemap);
                    break;
            }
        }

        public static bool DumpInfo(string cr2wPath, string savePath, int dumpFlags = DumpClassname | DumpImports)
        {
            var info = new Dictionary<string, object>();
            var cr2w = LoadCR2WFile(cr2wPath);
            if (cr2w == null)
                return false;

            info["path"] = cr2wPath.Replace('\\', '/');
            if ((dumpFlags & DumpClassname) > 0 && cr2w.chunks.Count > 0)
            {
                info["class"] = cr2w.chunks[0].REDType;
                if (cr2w.chunks[0].data is CEntityTemplate template && template.EntityObject.Reference != null)
                {
                    info["entityClass"] = template.EntityObject.Reference.REDType;
                }
            }
            if ((dumpFlags & DumpImports) > 0)
            {
                var imports = new List<string>();
                foreach (var i in cr2w.imports)
                {
                    imports.Add(i.DepotPathStr.Replace('\\', '/'));
                }
                imports.Sort();
                info["imports"] = imports;
            }

            var serializeSettings = new JsonSerializerSettings
            {
                TypeNameHandling = TypeNameHandling.None,
                NullValueHandling = NullValueHandling.Ignore
            };

            var jsonText = JsonConvert.SerializeObject(info, Newtonsoft.Json.Formatting.Indented, serializeSettings);
            File.WriteAllText(savePath, jsonText);
            return true;
        }
    }
}
