using System;
using System.Collections.Generic;
using UnityEngine;
using System.Runtime.InteropServices;
using IRIS.Node;
using IRIS.Utilities;

namespace IRIS.SceneLoader
{

    public class SimSceneLoader : MonoBehaviour
    {
        private SimMaterialResolver materialResolver;
        private SimAssetCache assetCache = new();
        private Dictionary<string, GameObject> _simObjectDict = new();
        private Dictionary<string, Transform> _simObjTransDict = new();
        private Dictionary<string, string> _simObjectContentHashes = new();
        private Dictionary<string, SimAssetCache.AssetRefs> _simObjectAssetRefs = new();

        void Awake()
        {
            materialResolver = SimSceneSpawner.Instance.GetMaterialResolver();
        }

        public void SetAssetCache(SimAssetCache cache)
        {
            assetCache = cache ?? new SimAssetCache();
        }

        public void InitializeServices(string sceneName)
        {
            gameObject.name = sceneName;
            IRISXRNode.Instance.ServiceManager.RegisterServiceCallback<SimObject, string>($"{gameObject.name}/CreateSimObject", CreateSimObjectCb);
            IRISXRNode.Instance.ServiceManager.RegisterServiceCallback<string, string>($"{gameObject.name}/SubscribeRigidObjectsController", SubscribeRigidObjectsControllerCb);
        }

        static void ApplyTransform(Transform uTransform, SimTransform simTrans)
        {
            uTransform.localPosition = simTrans.GetPos();
            uTransform.localRotation = simTrans.GetRot();
            uTransform.localScale = simTrans.GetScale();
        }

        void RegisterGameObject(SimObject simObject, GameObject simGameObject)
        {
            if (_simObjectDict.ContainsKey(simObject.name))
            {
                Debug.LogWarning($"SimObject with name {simObject.name} already exists, skipping registration.");
                return;
            }
            if (_simObjTransDict.ContainsKey(simObject.name))
            {
                Debug.LogWarning($"SimObject with id {simObject.name} already exists, skipping registration.");
                return;
            }
            _simObjectDict.Add(simObject.name, simGameObject);
            _simObjTransDict.Add(simObject.name, simGameObject.transform);
        }

        private string CreateSimObjectCb(SimObject simObject)
        {
            UnityMainThreadDispatcher.Instance.Enqueue(() =>
            {
                CreateSimObject(simObject);
            });
            return ResponseStatus.SUCCESS;
        }

        public void ReconcileScene(SimSceneConfig config, SimObject[] objects)
        {
            if (config != null && !string.IsNullOrEmpty(config.name))
            {
                gameObject.name = config.name;
            }

            if (assetCache == null)
            {
                assetCache = new SimAssetCache();
            }

            objects ??= Array.Empty<SimObject>();
            assetCache.BeginSceneUpdate(objects);
            try
            {
                HashSet<string> incomingNames = new();
                foreach (SimObject obj in objects)
                {
                    if (obj != null && !string.IsNullOrEmpty(obj.name))
                    {
                        incomingNames.Add(obj.name);
                    }
                }

                RemoveMissingObjects(incomingNames);

                int preserved = 0;
                int rebuilt = 0;
                int created = 0;
                foreach (SimObject obj in objects)
                {
                    if (obj == null || string.IsNullOrEmpty(obj.name)) continue;

                    if (_simObjectDict.TryGetValue(obj.name, out GameObject existing))
                    {
                        _simObjectContentHashes.TryGetValue(obj.name, out string existingHash);
                        if (!string.IsNullOrEmpty(obj.contentHash) &&
                            string.Equals(existingHash, obj.contentHash, StringComparison.Ordinal))
                        {
                            ApplyTransform(existing.transform, obj.trans);
                            preserved++;
                            continue;
                        }

                        DestroySimObjectTree(obj.name);
                        rebuilt++;
                    }
                    else
                    {
                        created++;
                    }

                    CreateSimObject(obj);
                    _simObjectContentHashes[obj.name] = obj.contentHash;
                }

                Debug.Log(
                    $"ReconcileScene objects={objects.Length} preserved={preserved} created={created} rebuilt={rebuilt} live={_simObjectDict.Count}"
                );
            }
            finally
            {
                assetCache.EndSceneUpdate();
            }
        }

        public void CreateSimObject(SimObject simObject)
        {
            if (_simObjectDict.ContainsKey(simObject.name))
            {
                Debug.LogWarning($"SimObject with name {simObject.name} already exists, skipping creation.");
                return;
            }
            GameObject newSimGameObject = new GameObject(simObject.name);
            if (!_simObjTransDict.ContainsKey(simObject.parent))
            {
                // Debug.Log($"Parent found for {simObject.name}: {simObject.parent}");
                newSimGameObject.transform.SetParent(transform, false);
            }
            else
            {
                newSimGameObject.transform.SetParent(_simObjTransDict[simObject.parent], false);
            }
            RegisterGameObject(simObject, newSimGameObject);
            if (!string.IsNullOrEmpty(simObject.contentHash))
            {
                _simObjectContentHashes[simObject.name] = simObject.contentHash;
            }
            ApplyTransform(newSimGameObject.transform, simObject.trans);
            if (simObject.visuals != null)
            {
                foreach (var visual in simObject.visuals)
                {
                    // Debug.Log($"Creating visual for {simObject.name} without mesh or texture");
                    GameObject visualObj = CreateSimVisual(visual);
                    if (visualObj != null)
                    {
                        visualObj.transform.SetParent(newSimGameObject.transform, false);
                    }
                }
            }
            if (assetCache == null)
            {
                assetCache = new SimAssetCache();
            }
            _simObjectAssetRefs[simObject.name] = assetCache.RetainObjectAssets(simObject);
        }

        private void RemoveMissingObjects(HashSet<string> incomingNames)
        {
            List<string> oldNames = new(_simObjectDict.Keys);
            oldNames.Sort((a, b) => ObjectDepth(b).CompareTo(ObjectDepth(a)));
            foreach (string oldName in oldNames)
            {
                if (!incomingNames.Contains(oldName))
                {
                    DestroySimObjectTree(oldName);
                }
            }
        }

        private int ObjectDepth(string name)
        {
            if (!_simObjTransDict.TryGetValue(name, out Transform target) || target == null)
            {
                return 0;
            }

            int depth = 0;
            Transform current = target;
            while (current != null && current != transform)
            {
                depth++;
                current = current.parent;
            }

            return depth;
        }

        private void DestroySimObjectTree(string name)
        {
            if (!_simObjectDict.TryGetValue(name, out GameObject root) || root == null)
            {
                _simObjectDict.Remove(name);
                _simObjTransDict.Remove(name);
                _simObjectContentHashes.Remove(name);
                ReleaseSimObjectAssetRefs(name);
                return;
            }

            Transform rootTransform = root.transform;
            List<string> removedNames = new();
            foreach (var entry in _simObjTransDict)
            {
                Transform candidate = entry.Value;
                if (candidate == null ||
                    candidate == rootTransform ||
                    candidate.IsChildOf(rootTransform))
                {
                    removedNames.Add(entry.Key);
                }
            }

            foreach (string removedName in removedNames)
            {
                _simObjectDict.Remove(removedName);
                _simObjTransDict.Remove(removedName);
                _simObjectContentHashes.Remove(removedName);
            }

            DestroyImmediate(root);

            foreach (string removedName in removedNames)
            {
                ReleaseSimObjectAssetRefs(removedName);
            }
        }

        private void ReleaseSimObjectAssetRefs(string name)
        {
            if (_simObjectAssetRefs.TryGetValue(name, out SimAssetCache.AssetRefs refs))
            {
                assetCache?.ReleaseObjectAssets(refs);
                _simObjectAssetRefs.Remove(name);
            }
        }

        private void ReleaseAllObjectAssetRefs()
        {
            List<string> names = new(_simObjectAssetRefs.Keys);
            foreach (string name in names)
            {
                ReleaseSimObjectAssetRefs(name);
            }
        }

        public GameObject CreateSimVisual(SimVisual simVisual)
        {
            if (_simObjTransDict.ContainsKey(simVisual.name))
            {
                Debug.LogWarning($"SimVisualObject with name {simVisual.name} already exists, skipping creation.");
                return null;
            }
            GameObject visualObj;
            // Debug.Log($"Creating visual for {simVisual.name} with type {simVisual.type}");
            switch (simVisual.type)
            {
                case "CUBE":
                    visualObj = GameObject.CreatePrimitive(PrimitiveType.Cube);
                    break;
                case "PLANE":
                    visualObj = GameObject.CreatePrimitive(PrimitiveType.Plane);
                    break;
                case "CYLINDER":
                    visualObj = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
                    break;
                case "CAPSULE":
                    visualObj = GameObject.CreatePrimitive(PrimitiveType.Capsule);
                    break;
                case "SPHERE":
                    visualObj = GameObject.CreatePrimitive(PrimitiveType.Sphere);
                    break;
                case "MESH":
                    visualObj = new GameObject(simVisual.name, typeof(MeshFilter), typeof(MeshRenderer));
                    if (simVisual.mesh == null)
                    {
                        Debug.LogWarning($"SimVisual {simVisual.name} has no mesh data, creating an empty GameObject.");
                        return null;
                    }
                    Mesh mesh = ResolveMesh(simVisual.mesh, simVisual.name);
                    if (mesh == null)
                    {
                        Debug.LogWarning($"SimVisual {simVisual.name} mesh could not be resolved.");
                        return null;
                    }
                    visualObj.GetComponent<MeshFilter>().sharedMesh = mesh;
                    break;
                default:
                    Debug.LogWarning($"Unknown SimVisual type {simVisual.type}, creating an empty GameObject.");
                    return null;
            }
            Renderer visualRenderer = visualObj.GetComponent<Renderer>();
            if (visualRenderer != null)
            {
                ApplyMaterial(simVisual, visualRenderer);
            }
            ApplyTransform(visualObj.transform, simVisual.trans);
            return visualObj;
        }

        private Mesh ResolveMesh(SimMesh simMesh, string name)
        {
            if (assetCache == null)
            {
                assetCache = new SimAssetCache();
            }

            return assetCache.GetOrCreateMesh(simMesh, name);
        }

        private void ApplyMaterial(SimVisual simVisual, Renderer renderer)
        {
            if (simVisual.material == null)
            {
                materialResolver.ApplyMaterial(simVisual, renderer);
                return;
            }

            if (assetCache == null)
            {
                assetCache = new SimAssetCache();
            }

            Material material = assetCache.GetOrCreateMaterial(
                simVisual.material,
                materialDef =>
                {
                    SimVisual resolvedVisual = new SimVisual
                    {
                        name = simVisual.name,
                        type = simVisual.type,
                        mesh = simVisual.mesh,
                        material = materialDef,
                        trans = simVisual.trans
                    };
                    Material created = materialResolver.CreateMaterialInstance(resolvedVisual);
                    ApplyTexture(materialDef, created);
                    return created;
                }
            );

            if (material != null)
            {
                renderer.sharedMaterial = material;
            }
        }

        private void ApplyTexture(SimMaterial materialDef, Material material)
        {
            if (materialDef?.texture == null || material == null) return;

            SimTexture textureDef = assetCache.ResolveTextureDefinition(materialDef.texture);
            Texture2D texture = assetCache.GetOrCreateTexture(textureDef ?? materialDef.texture);
            if (texture == null) return;

            material.mainTexture = texture;
            float[] textureScale = textureDef?.textureScale ?? materialDef.texture.textureScale;
            if (textureScale != null && textureScale.Length >= 2)
            {
                material.mainTextureScale = new Vector2(textureScale[0], textureScale[1]);
            }
            else
            {
                material.mainTextureScale = Vector2.one;
            }
        }

        public void BuildMesh(SimMesh simMesh, GameObject visualObj)
        {
            Debug.Log($"Building mesh for {visualObj.name}");
            MeshFilter meshFilter = visualObj.GetComponent<MeshFilter>();
            meshFilter.sharedMesh = new Mesh();
            meshFilter.sharedMesh.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32;
            meshFilter.sharedMesh.name = $"{visualObj.name}_Mesh";
            meshFilter.sharedMesh.vertices = DecodeArray<Vector3>(simMesh.vertices, 0, simMesh.vertices.Length);
            meshFilter.sharedMesh.normals = DecodeArray<Vector3>(simMesh.normals, 0, simMesh.normals.Length);
            meshFilter.sharedMesh.triangles = DecodeArray<int>(simMesh.indices, 0, simMesh.indices.Length);
            if (simMesh.uv != null)
            {
                meshFilter.sharedMesh.uv = DecodeArray<Vector2>(simMesh.uv, 0, simMesh.uv.Length);
            }
        }

        public void BuildTexture(SimTexture simTex, Material mat)
        {
            Texture2D tex = new Texture2D(2, 2); 
            // LoadImage automatically decodes the JPEG header and data
            if (tex.LoadImage(simTex.textureData)) 
            {
                tex.Apply();
                mat.mainTexture = tex;
                mat.mainTextureScale = new Vector2(simTex.textureScale[0], simTex.textureScale[1]);
            }
            else 
            {
                Debug.LogError("Failed to decode the JPEG/PNG data.");
            }
        }

        private string SubscribeRigidObjectsControllerCb(string url)
        {
            UnityMainThreadDispatcher.Instance.Enqueue(() =>
            {
                RigidObjectsController rigidObjectsController = GetComponent<RigidObjectsController>();
                rigidObjectsController.StartSubscription(url);
            });
            return ResponseStatus.SUCCESS;
        }


        public static T[] DecodeArray<T>(byte[] data, int start, int length) where T : struct
        {
            return MemoryMarshal.Cast<byte, T>(new ReadOnlySpan<byte>(data, start, length)).ToArray();
        }

        public Dictionary<string, Transform> GetObjectsTrans()
        {
            return _simObjTransDict;
        }

        private void OnDestroy()
        {
            Debug.LogWarning($"Destroying SimSceneLoader for scene {gameObject.name}");
            IRISXRNode.Instance.ServiceManager.UnregisterServiceCallback($"{gameObject.name}/CreateSimObject");
            IRISXRNode.Instance.ServiceManager.UnregisterServiceCallback($"{gameObject.name}/SubscribeRigidObjectsController");
            ReleaseAllObjectAssetRefs();
            _simObjectDict.Clear();
            _simObjTransDict.Clear();
            _simObjectContentHashes.Clear();
            _simObjectAssetRefs.Clear();
            materialResolver?.Cleanup();
            Debug.LogWarning($"SimSceneLoader for scene {gameObject.name} destroyed");
        }

    }
}
