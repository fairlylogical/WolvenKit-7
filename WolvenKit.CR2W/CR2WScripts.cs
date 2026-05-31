using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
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
        /// Merges multiple CSkeletalAnimationSet CR2W files into one. The base file's metadata
        /// (skeleton, streaming settings, etc.) is preserved; all animations from each additional
        /// file are appended to the base file's animation list.
        /// </summary>
        /// <param name="baseFile">Mandatory base animset; its metadata is used for the output.</param>
        /// <param name="additionalFiles">Optional additional animsets whose animations are appended.</param>
        /// <returns>The mutated baseFile containing all concatenated animations.</returns>
        public static CR2WFile MergeAnimationSets(CR2WFile baseFile, IEnumerable<CR2WFile> additionalFiles = null)
        {
            var baseAnimSet = baseFile.chunks.Select(c => c.data).OfType<CSkeletalAnimationSet>().FirstOrDefault()
                ?? throw new InvalidOperationException("Base file does not contain a CSkeletalAnimationSet chunk");

            if (baseAnimSet.Animations == null)
                baseAnimSet.Animations = new CArray<CPtr<CSkeletalAnimationSetEntry>>(baseFile, baseAnimSet, "animations")
                    { Elementtype = "ptr:CSkeletalAnimationSetEntry", IsSerialized = true };

            foreach (var srcFile in additionalFiles ?? Enumerable.Empty<CR2WFile>())
            {
                var srcAnimSet = srcFile.chunks.Select(c => c.data).OfType<CSkeletalAnimationSet>().FirstOrDefault();
                if (srcAnimSet?.Animations == null) continue;

                // We cannot simply do baseAnimSet.Animations.AddRange(srcAnimSet.Animations)
                // because every CR2WExportWrapper has a readonly cr2w field binding it to its
                // source file, and CPtr.Write() computes the index as
                //   chunk.cr2w.chunks.IndexOf(chunk)
                // Chunks added to baseFile but still owned by srcFile would produce wrong
                // (or -1) indices on write. Every chunk and CVariable must be deep-copied
                // so they are owned by baseFile.
                var copyAction = new CR2WCopyAction
                {
                    SourceFile = srcFile,
                    DestinationFile = baseFile,
                    DestinationChunk = baseFile.chunks[0],
                };

                // Pass 1 — allocate a destination chunk for every source chunk we need.
                // The full map must exist before any Copy() call so CPtr remapping works.
                foreach (var animPtr in srcAnimSet.Animations.Elements)
                {
                    if (animPtr.Reference == null) continue;
                    foreach (var srcChunk in CollectVirtualSubtree(animPtr.Reference))
                    {
                        if (!copyAction.chunkTranslation.ContainsKey(srcChunk))
                            copyAction.chunkTranslation[srcChunk] =
                                baseFile.CreateChunk(srcChunk.data.REDType, baseFile.chunks.Count);
                    }
                }

                // Pass 2 — deep-copy CVariable data (CPtr references remapped via the
                // translation map) and restore the chunk parent/virtual-parent hierarchy.
                foreach (var kv in copyAction.chunkTranslation)
                {
                    copyAction.DestinationChunk = kv.Value;
                    kv.Value.CreateDefaultData(kv.Key.data.Copy(copyAction));
                    kv.Value.data.VarChunkIndex = kv.Value.ChunkIndex;
                    kv.Value.ParentChunk = copyAction.TryLookupReference(kv.Key.ParentChunk);
                    kv.Value.MountChunkVirtually(copyAction.TryLookupReference(kv.Key.VirtualParentChunk), true);
                }

                // Pass 3 — append one CPtr per animation entry to the base Animations array.
                foreach (var animPtr in srcAnimSet.Animations.Elements)
                {
                    CR2WExportWrapper destChunk;
                    if (animPtr.Reference == null || !copyAction.chunkTranslation.TryGetValue(animPtr.Reference, out destChunk))
                        continue;
                    var ptr = new CPtr<CSkeletalAnimationSetEntry>(baseFile, baseAnimSet.Animations, "");
                    ptr.SetValue(destChunk);
                    baseAnimSet.Animations.AddVariable(ptr);
                }
            }

            return baseFile;
        }

        /// <summary>
        /// File-path convenience wrapper: loads files, merges, writes result to outputPath.
        /// </summary>
        public static bool MergeAnimationSets(
            string basePath,
            IEnumerable<string> additionalPaths,
            string outputPath)
        {
            var baseFile = LoadCR2WFile(basePath);
            if (baseFile == null) return false;

            var additionals = (additionalPaths ?? Enumerable.Empty<string>())
                .Where(File.Exists)
                .Select(LoadCR2WFile)
                .Where(f => f != null);

            MergeAnimationSets(baseFile, additionals);
            SaveCR2WFile(baseFile, outputPath);
            return true;
        }

        // Breadth-first collection of a chunk's virtual-children subtree (inclusive).
        private static List<CR2WExportWrapper> CollectVirtualSubtree(CR2WExportWrapper root)
        {
            var result = new List<CR2WExportWrapper>();
            var queue = new Queue<CR2WExportWrapper>();
            queue.Enqueue(root);
            while (queue.Count > 0)
            {
                var chunk = queue.Dequeue();
                if (result.Contains(chunk)) continue;
                result.Add(chunk);
                foreach (var child in chunk.VirtualChildrenChunks)
                    queue.Enqueue(child);
            }
            return result;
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
