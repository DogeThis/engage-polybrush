using UnityEngine;
using System.Collections.Generic;
using System.Linq;
using UnityEngine.Polybrush;
using System.IO;

namespace UnityEditor.Polybrush
{
    /// <summary>
    /// Texture mask painter brush mode for MapBlend shader.
    /// Paints to a mask texture instead of vertex colors.
    /// </summary>
    internal class BrushModeTextureMask : BrushModeMesh
    {
        public enum ChannelMode
        {
            Red,    // AlbedoMap0
            Green,  // AlbedoMap1
            Blue,   // AlbedoMap2
            Alpha,  // AlbedoMap3
            Eraser  // Clear all (shows AlbedoMap4)
        }
        
        public enum SaveMode
        {
            Manual,         // Never auto-save
            EveryStroke,    // Save after each stroke
            OnIdle          // Save after idle time
        }

        class EditableObjectData
        {
            public Material TargetMaterial;
            public Texture2D MaskTexture;
            public Texture2D EditableTexture;
            public Texture2D PreviewTexture; // For real-time preview during stroke
            public Texture2D[] AlbedoTextures = new Texture2D[5];
            public string MaskTexturePath;
            public bool IsMapBlendShader;
            public bool IsStrokeInProgress;
            public Dictionary<PolyEdge, List<int>> TriangleLookup;
            public TexturePaintUndoRecord UndoRecord; // For tracking undo/redo
        }

        // Painting settings
        [SerializeField] internal ChannelMode currentChannel = ChannelMode.Red;
        [SerializeField] SaveMode saveMode = SaveMode.EveryStroke;
        [SerializeField] float idleSaveTime = 2.0f; // seconds to wait before saving on idle
        
        Dictionary<EditableObject, EditableObjectData> m_EditableObjectsData = new Dictionary<EditableObject, EditableObjectData>();
        
        // Idle save tracking
        float m_LastStrokeTime = 0f;  // Time when last stroke finished
        float m_LastSaveTime = 0f;     // Time when last save occurred
        bool m_HasUnsavedChanges = false;

        internal override string UndoMessage { get { return "Texture Mask Paint"; } }
        protected override string ModeSettingsHeader { get { return ""; } }
        protected override string DocsLink { get { return ""; } }

        internal override void OnEnable()
        {
            base.OnEnable();
            // Subscribe to editor update for idle save checking
            EditorApplication.update += CheckIdleSave;
        }

        internal override void OnDisable()
        {
            // Unsubscribe from editor update
            EditorApplication.update -= CheckIdleSave;
            
            // Save any pending changes and clean up
            foreach (var kvp in m_EditableObjectsData)
            {
                if (kvp.Value.EditableTexture != null)
                {
                    SaveTextureToAsset(kvp.Value);
                }
                
                // Clear material property blocks when disabling the tool
                MeshRenderer mr = kvp.Key.gameObjectAttached.GetComponent<MeshRenderer>();
                if (mr != null)
                {
                    MaterialPropertyBlock props = new MaterialPropertyBlock();
                    props.Clear();
                    mr.SetPropertyBlock(props);
                }
                
                // Clean up undo record
                if (kvp.Value.UndoRecord != null)
                {
                    DestroyImmediate(kvp.Value.UndoRecord);
                }
            }
            
            base.OnDisable();
        }

        internal override bool SetDefaultSettings()
        {
            currentChannel = ChannelMode.Red;
            saveMode = SaveMode.EveryStroke;
            idleSaveTime = 2.0f;
            return true;
        }
        
        void CheckIdleSave()
        {
            // Check for idle save - save after X seconds since last stroke completed
            if (saveMode == SaveMode.OnIdle && m_HasUnsavedChanges)
            {
                float timeSinceLastStroke = Time.realtimeSinceStartup - m_LastStrokeTime;
                if (timeSinceLastStroke >= idleSaveTime)
                {
                    SaveAllTextures();
                    m_LastSaveTime = Time.realtimeSinceStartup;
                    // Force a repaint to update the UI
                    SceneView.RepaintAll();
                    Debug.Log($"Auto-saved texture after {idleSaveTime:F1} seconds of idle time");
                }
            }
        }

        internal override void DrawGUI(BrushSettings brushSettings)
        {
            base.DrawGUI(brushSettings);
            
            // Check for Ctrl+S
            Event e = Event.current;
            if (e.type == EventType.KeyDown && e.control && e.keyCode == KeyCode.S)
            {
                SaveAllTextures();
                e.Use();
            }

            EditorGUILayout.Space();

            // Get current target data if available
            EditableObjectData currentData = null;
            if (m_EditableObjectsData.Count > 0)
            {
                currentData = m_EditableObjectsData.Values.FirstOrDefault();
            }

            // Channel selection with texture previews
            EditorGUILayout.LabelField("Select Texture Channel", EditorStyles.boldLabel);
            
            if (currentData != null && currentData.IsMapBlendShader)
            {
                DrawChannelSelector(currentData);
            }
            else
            {
                EditorGUILayout.HelpBox("Select an object with a MapBlend shader material", MessageType.Info);
            }

            EditorGUILayout.Space();
            
            EditorGUILayout.HelpBox("Hold Ctrl while painting to erase the selected channel", MessageType.Info);

            EditorGUILayout.Space();

            // Save options
            EditorGUILayout.LabelField("Save Options", EditorStyles.boldLabel);
            saveMode = (SaveMode)EditorGUILayout.EnumPopup("Save Mode", saveMode);
            
            if (saveMode == SaveMode.OnIdle)
            {
                idleSaveTime = EditorGUILayout.Slider("Save after (seconds)", idleSaveTime, 0.5f, 10f);
                EditorGUILayout.HelpBox($"Will auto-save {idleSaveTime:F1} seconds after last stroke", MessageType.None);
            }
            
            if (m_HasUnsavedChanges)
            {
                EditorGUILayout.HelpBox("Unsaved changes pending", MessageType.Warning);
            }

            // Actions
            EditorGUILayout.Space();
            if (currentData != null && currentData.EditableTexture != null)
            {
                if (GUILayout.Button("Save Texture", GUILayout.Height(30)))
                {
                    SaveTextureToAsset(currentData);
                    m_HasUnsavedChanges = false;
                }

                if (currentData.MaskTexture == null)
                {
                    if (GUILayout.Button("Create New Mask Texture"))
                    {
                        CreateNewMaskTexture(currentData);
                    }
                }
            }
        }

        void DrawChannelSelector(EditableObjectData data)
        {
            const int buttonSize = 64;
            const int buttonsPerRow = 3;
            const int buttonSpacing = 5;
            const int labelHeight = 20;
            
            var textureOptions = new (Texture2D tex, ChannelMode mode, string label, Color tint)[]
            {
                (data.AlbedoTextures[0], ChannelMode.Red, "Texture 0", Color.red),
                (data.AlbedoTextures[1], ChannelMode.Green, "Texture 1", Color.green),
                (data.AlbedoTextures[2], ChannelMode.Blue, "Texture 2", Color.blue),
                (data.AlbedoTextures[3], ChannelMode.Alpha, "Texture 3", Color.white),
                (data.AlbedoTextures[4], ChannelMode.Eraser, "Base/Erase", Color.gray)
            };

            GUIStyle textureButtonStyle = new GUIStyle(GUI.skin.button);
            textureButtonStyle.padding = new RectOffset(2, 2, 2, 2);

            for (int i = 0; i < textureOptions.Length; i++)
            {
                if (i % buttonsPerRow == 0)
                {
                    EditorGUILayout.BeginHorizontal();
                }
                
                var option = textureOptions[i];
                bool isSelected = currentChannel == option.mode;
                
                GUI.backgroundColor = isSelected ? option.tint : Color.white;
                
                if (GUILayout.Button(new GUIContent(), textureButtonStyle, 
                    GUILayout.Width(buttonSize + buttonSpacing * 2), GUILayout.Height(buttonSize + labelHeight)))
                {
                    currentChannel = option.mode;
                }
                
                Rect buttonRect = GUILayoutUtility.GetLastRect();
                
                // Draw texture preview or placeholder
                Rect textureRect = new Rect(buttonRect.x + buttonSpacing, buttonRect.y + buttonSpacing, buttonSize, buttonSize);
                if (option.tex != null)
                {
                    GUI.DrawTexture(textureRect, option.tex, ScaleMode.ScaleToFit);
                }
                else
                {
                    EditorGUI.DrawRect(textureRect, new Color(0.3f, 0.3f, 0.3f, 1f));
                    GUI.Label(textureRect, "No\nTexture", new GUIStyle(EditorStyles.centeredGreyMiniLabel) 
                    { 
                        alignment = TextAnchor.MiddleCenter,
                        normal = { textColor = Color.white }
                    });
                }
                
                // Draw label with more space
                Rect labelRect = new Rect(buttonRect.x, buttonRect.y + buttonSize + buttonSpacing * 2, buttonRect.width, labelHeight - buttonSpacing);
                GUI.Label(labelRect, option.label, new GUIStyle(EditorStyles.miniLabel) 
                { 
                    alignment = TextAnchor.UpperCenter,
                    fontSize = 10,
                    wordWrap = true
                });
                
                if ((i + 1) % buttonsPerRow == 0 || i == textureOptions.Length - 1)
                {
                    EditorGUILayout.EndHorizontal();
                }
            }
            
            GUI.backgroundColor = Color.white;
        }

        internal override void OnBrushEnter(EditableObject target, BrushSettings settings)
        {
            base.OnBrushEnter(target, settings);

            if (target.graphicsMesh == null)
                return;

            EditableObjectData data;
            bool isNewData = false;
            if (!m_EditableObjectsData.TryGetValue(target, out data))
            {
                data = new EditableObjectData();
                m_EditableObjectsData.Add(target, data);
                isNewData = true;
            }

            // Only reload textures if this is a new object or textures aren't loaded yet
            // This prevents reloading during save operations
            if (isNewData || data.EditableTexture == null)
            {
                // Get the material and check if it's MapBlend
                MeshRenderer mr = target.gameObjectAttached.GetComponent<MeshRenderer>();
                if (mr != null && mr.sharedMaterial != null)
                {
                    Material mat = mr.sharedMaterial;
                    data.TargetMaterial = mat;
                    data.IsMapBlendShader = mat.shader.name == "CustomRP/Map/MapBlend";

                    if (data.IsMapBlendShader)
                    {
                        // Load textures from material
                        LoadTexturesFromMaterial(data, mat);
                        
                        // Setup triangle lookup for fill mode
                        data.TriangleLookup = PolyMeshUtility.GetAdjacentTriangles(target.editMesh);
                        
                        // Apply the current texture to the preview
                        if (data.EditableTexture != null)
                        {
                            UpdateMaterialPreview(data);
                        }
                    }
                }
            }
            else
            {
                // Just update the preview if textures are already loaded
                UpdateMaterialPreview(data);
            }
        }

        void LoadTexturesFromMaterial(EditableObjectData data, Material material)
        {
            // Load mask texture
            data.MaskTexture = material.GetTexture("_MaskMap") as Texture2D;
            if (data.MaskTexture != null)
            {
                data.MaskTexturePath = AssetDatabase.GetAssetPath(data.MaskTexture);
                
                // Create editable copy and preview texture
                if (data.MaskTexture.isReadable)
                {
                    Color[] pixels = data.MaskTexture.GetPixels();
                    
                    // Editable texture (persistent state)
                    data.EditableTexture = new Texture2D(data.MaskTexture.width, data.MaskTexture.height, TextureFormat.RGBA32, false);
                    data.EditableTexture.name = data.MaskTexture.name + "_editing";
                    data.EditableTexture.SetPixels(pixels);
                    data.EditableTexture.Apply();
                    
                    // Preview texture (for real-time painting)
                    data.PreviewTexture = new Texture2D(data.MaskTexture.width, data.MaskTexture.height, TextureFormat.RGBA32, false);
                    data.PreviewTexture.name = data.MaskTexture.name + "_preview";
                    data.PreviewTexture.SetPixels(pixels);
                    data.PreviewTexture.Apply();
                    
                    // Create undo record for this texture
                    data.UndoRecord = ScriptableObject.CreateInstance<TexturePaintUndoRecord>();
                    data.UndoRecord.hideFlags = HideFlags.HideAndDontSave;
                }
                else
                {
                    Debug.LogError("Mask texture is not readable! Enable Read/Write in texture import settings.");
                }
            }

            // Load albedo textures for preview
            data.AlbedoTextures[0] = material.GetTexture("_AlbedoMap0") as Texture2D;
            data.AlbedoTextures[1] = material.GetTexture("_AlbedoMap1") as Texture2D;
            data.AlbedoTextures[2] = material.GetTexture("_AlbedoMap2") as Texture2D;
            data.AlbedoTextures[3] = material.GetTexture("_AlbedoMap3") as Texture2D;
            data.AlbedoTextures[4] = material.GetTexture("_AlbedoMap4") as Texture2D;
        }

        internal override void OnBrushMove(BrushTarget target, BrushSettings settings)
        {
            base.OnBrushMove(target, settings);

            // For texture painting, we don't want to paint on hover
            // We only paint when OnBrushApply is called (when mouse is clicked)
            // OnBrushMove is just for preview/cursor display
        }

        void PaintBrush(BrushTarget target, EditableObjectData data, BrushSettings settings, bool invert, bool usePreview = false)
        {
            foreach (var hit in target.raycastHits)
            {
                if (hit.triangle < 0) continue;

                // Get UV coordinate at hit point
                Vector2 uv = GetUVAtHitPoint(target.editableObject, hit);
                
                // Paint at this UV
                PaintAtUV(data, uv, settings, invert, usePreview);
            }
        }

        void PaintAtUV(EditableObjectData data, Vector2 uv, BrushSettings settings, bool invert, bool usePreview = false)
        {
            Texture2D targetTexture = usePreview ? data.PreviewTexture : data.EditableTexture;
            if (targetTexture == null) return;

            int centerX = Mathf.RoundToInt(uv.x * targetTexture.width);
            int centerY = Mathf.RoundToInt(uv.y * targetTexture.height);
            
            // Brush radius in pixels - use radius from BrushSettings
            int brushRadius = Mathf.RoundToInt(settings.radius * targetTexture.width * 0.01f);
            
            int minX = Mathf.Max(0, centerX - brushRadius);
            int maxX = Mathf.Min(targetTexture.width - 1, centerX + brushRadius);
            int minY = Mathf.Max(0, centerY - brushRadius);
            int maxY = Mathf.Min(targetTexture.height - 1, centerY + brushRadius);
            
            Color[] pixels = targetTexture.GetPixels(minX, minY, maxX - minX + 1, maxY - minY + 1);
            
            for (int y = minY; y <= maxY; y++)
            {
                for (int x = minX; x <= maxX; x++)
                {
                    float distance = Vector2.Distance(new Vector2(x, y), new Vector2(centerX, centerY));
                    
                    if (distance <= brushRadius)
                    {
                        // Calculate falloff magnitude for inner/outer radius
                        // When falloff = 0, all falloff. When falloff = 1, no falloff (full strength to edge)
                        float falloffMag = Mathf.Max(brushRadius - brushRadius * settings.falloff, 0.00001f);
                        
                        // Calculate weight based on distance and falloff settings
                        float delta = brushRadius - distance;
                        float normalizedFalloff = 1f - Mathf.Clamp(delta / falloffMag, 0f, 1f);
                        float falloffValue = settings.falloffCurve.Evaluate(Mathf.Clamp01(normalizedFalloff));
                        float paintStrength = settings.strength * falloffValue;
                        
                        int pixelIndex = (y - minY) * (maxX - minX + 1) + (x - minX);
                        Color currentColor = pixels[pixelIndex];
                        
                        if (currentChannel == ChannelMode.Eraser)
                        {
                            // Eraser mode always clears all channels
                            currentColor = Color.Lerp(currentColor, Color.clear, paintStrength);
                        }
                        else if (invert)
                        {
                            // Control key held - erase the selected channel only
                            switch (currentChannel)
                            {
                                case ChannelMode.Red:
                                    currentColor.r = Mathf.Lerp(currentColor.r, 0f, paintStrength);
                                    break;
                                case ChannelMode.Green:
                                    currentColor.g = Mathf.Lerp(currentColor.g, 0f, paintStrength);
                                    break;
                                case ChannelMode.Blue:
                                    currentColor.b = Mathf.Lerp(currentColor.b, 0f, paintStrength);
                                    break;
                                case ChannelMode.Alpha:
                                    currentColor.a = Mathf.Lerp(currentColor.a, 0f, paintStrength);
                                    break;
                            }
                        }
                        else
                        {
                            // Normal paint mode - add to the selected channel
                            switch (currentChannel)
                            {
                                case ChannelMode.Red:
                                    currentColor.r = Mathf.Lerp(currentColor.r, 1f, paintStrength);
                                    break;
                                case ChannelMode.Green:
                                    currentColor.g = Mathf.Lerp(currentColor.g, 1f, paintStrength);
                                    break;
                                case ChannelMode.Blue:
                                    currentColor.b = Mathf.Lerp(currentColor.b, 1f, paintStrength);
                                    break;
                                case ChannelMode.Alpha:
                                    currentColor.a = Mathf.Lerp(currentColor.a, 1f, paintStrength);
                                    break;
                            }
                        }
                        
                        pixels[pixelIndex] = currentColor;
                    }
                }
            }
            
            targetTexture.SetPixels(minX, minY, maxX - minX + 1, maxY - minY + 1, pixels);
            targetTexture.Apply();
        }


        Vector2 GetUVAtHitPoint(EditableObject editableObject, PolyRaycastHit hit)
        {
            // Get the triangle vertices
            int[] triangles = editableObject.editMesh.GetTriangles();
            Vector3[] vertices = editableObject.editMesh.vertices;
            
            // Get UVs - uv0 is a List<Vector4> in PolyMesh
            List<Vector4> uv0List = editableObject.editMesh.uv0;
            if (uv0List == null || uv0List.Count == 0)
                return Vector2.zero;
                
            // Convert to Vector2 array for easier use
            Vector2[] uvs = new Vector2[uv0List.Count];
            for (int i = 0; i < uv0List.Count; i++)
            {
                uvs[i] = new Vector2(uv0List[i].x, uv0List[i].y);
            }
            
            if (hit.triangle < 0 || hit.triangle * 3 + 2 >= triangles.Length)
                return Vector2.zero;
            
            int i0 = triangles[hit.triangle * 3];
            int i1 = triangles[hit.triangle * 3 + 1];
            int i2 = triangles[hit.triangle * 3 + 2];
            
            // Get triangle vertices
            Vector3 v0 = vertices[i0];
            Vector3 v1 = vertices[i1];
            Vector3 v2 = vertices[i2];
            
            // Calculate barycentric coordinates
            Vector3 baryCoord = GetBarycentricCoordinate(hit.position, v0, v1, v2);
            
            // Interpolate UV coordinates
            Vector2 uv = uvs[i0] * baryCoord.x + uvs[i1] * baryCoord.y + uvs[i2] * baryCoord.z;
            
            return uv;
        }
        
        Vector3 GetBarycentricCoordinate(Vector3 point, Vector3 a, Vector3 b, Vector3 c)
        {
            Vector3 v0 = c - a;
            Vector3 v1 = b - a;
            Vector3 v2 = point - a;
            
            float dot00 = Vector3.Dot(v0, v0);
            float dot01 = Vector3.Dot(v0, v1);
            float dot02 = Vector3.Dot(v0, v2);
            float dot11 = Vector3.Dot(v1, v1);
            float dot12 = Vector3.Dot(v1, v2);
            
            float invDenom = 1 / (dot00 * dot11 - dot01 * dot01);
            float u = (dot11 * dot02 - dot01 * dot12) * invDenom;
            float v = (dot00 * dot12 - dot01 * dot02) * invDenom;
            
            return new Vector3(1.0f - u - v, v, u);
        }

        void UpdateMaterialPreview(EditableObjectData data, bool usePreview = false)
        {
            Texture2D textureToDisplay = usePreview ? data.PreviewTexture : data.EditableTexture;
            
            if (data.TargetMaterial != null && textureToDisplay != null)
            {
                // Use MaterialPropertyBlock for non-destructive preview
                MeshRenderer mr = m_EditableObjectsData.FirstOrDefault(x => x.Value == data).Key.gameObjectAttached.GetComponent<MeshRenderer>();
                if (mr != null)
                {
                    MaterialPropertyBlock props = new MaterialPropertyBlock();
                    mr.GetPropertyBlock(props);
                    props.SetTexture("_MaskMap", textureToDisplay);
                    mr.SetPropertyBlock(props);
                    
                    SceneView.RepaintAll();
                }
            }
        }

        internal override void OnBrushExit(EditableObject target)
        {
            base.OnBrushExit(target);

            if (m_EditableObjectsData.TryGetValue(target, out EditableObjectData data))
            {
                // Save if there are unsaved changes and save mode is not Manual
                if (m_HasUnsavedChanges && saveMode != SaveMode.Manual && data.EditableTexture != null)
                {
                    SaveTextureToAsset(data);
                    m_HasUnsavedChanges = false;
                }

                // Don't clear the MaterialPropertyBlock - keep showing the edited texture
                // The preview should persist until we enter a different object or disable the tool
                
                // Clean up undo record
                if (data.UndoRecord != null)
                {
                    DestroyImmediate(data.UndoRecord);
                }
                
                m_EditableObjectsData.Remove(target);
            }
        }

        internal override void OnBrushBeginApply(BrushTarget target, BrushSettings settings)
        {
            // Register undo at the beginning of a stroke
            RegisterUndo(target);
            base.OnBrushBeginApply(target, settings);
        }

        internal override void OnBrushApply(BrushTarget target, BrushSettings settings)
        {
            if (!Util.IsValid(target) || !m_EditableObjectsData.ContainsKey(target.editableObject))
                return;

            var data = m_EditableObjectsData[target.editableObject];
            if (!data.IsMapBlendShader || data.EditableTexture == null || data.PreviewTexture == null)
                return;

            // Start a new stroke if not already in progress
            if (!data.IsStrokeInProgress)
            {
                data.IsStrokeInProgress = true;
                // Copy current editable state to preview for this stroke
                Color[] editablePixels = data.EditableTexture.GetPixels();
                data.PreviewTexture.SetPixels(editablePixels);
                data.PreviewTexture.Apply();
            }

            bool invert = settings.isUserHoldingControl;
            
            // Apply painting to PREVIEW texture only (always brush mode now)
            PaintBrush(target, data, settings, invert, true);

            // Update material preview with preview texture
            UpdateMaterialPreview(data, true);
            
            base.OnBrushApply(target, settings);
        }
        
        internal override void OnBrushFinishApply(BrushTarget target, BrushSettings settings)
        {
            if (!Util.IsValid(target) || !m_EditableObjectsData.ContainsKey(target.editableObject))
                return;

            var data = m_EditableObjectsData[target.editableObject];
            if (!data.IsMapBlendShader || data.EditableTexture == null || data.PreviewTexture == null)
                return;

            if (data.IsStrokeInProgress)
            {
                // Copy preview result to editable texture
                Color[] previewPixels = data.PreviewTexture.GetPixels();
                data.EditableTexture.SetPixels(previewPixels);
                data.EditableTexture.Apply();
                
                // Mark as having unsaved changes and record stroke completion time
                m_HasUnsavedChanges = true;
                m_LastStrokeTime = Time.realtimeSinceStartup;
                
                // Handle save based on mode
                if (saveMode == SaveMode.EveryStroke)
                {
                    SaveTextureToAsset(data);
                    m_HasUnsavedChanges = false;
                    m_LastSaveTime = Time.realtimeSinceStartup;
                }
                // For OnIdle mode, we'll handle saving in DrawGUI update
                
                // Update material with final texture
                UpdateMaterialPreview(data, false);
                
                data.IsStrokeInProgress = false;
            }
            
            base.OnBrushFinishApply(target, settings);
        }

        void SaveAllTextures()
        {
            foreach (var kvp in m_EditableObjectsData)
            {
                if (kvp.Value.EditableTexture != null)
                {
                    SaveTextureToAsset(kvp.Value);
                }
            }
            m_HasUnsavedChanges = false;
            m_LastSaveTime = Time.realtimeSinceStartup;
        }
        
        void SaveTextureToAsset(EditableObjectData data)
        {
            if (data.EditableTexture == null)
                return;

            string path = data.MaskTexturePath;
            if (string.IsNullOrEmpty(path) && data.MaskTexture != null)
            {
                path = AssetDatabase.GetAssetPath(data.MaskTexture);
            }

            if (!string.IsNullOrEmpty(path))
            {
                // Save to existing path
                byte[] bytes = data.EditableTexture.EncodeToPNG();
                string fullPath = Path.GetFullPath(Path.Combine(Application.dataPath, "..", path));
                File.WriteAllBytes(fullPath, bytes);
                AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
                
                // Ensure import settings
                TextureImporter importer = AssetImporter.GetAtPath(path) as TextureImporter;
                if (importer != null)
                {
                    bool needsReimport = false;
                    if (!importer.isReadable) { importer.isReadable = true; needsReimport = true; }
                    if (importer.textureCompression != TextureImporterCompression.Uncompressed) 
                    { 
                        importer.textureCompression = TextureImporterCompression.Uncompressed; 
                        needsReimport = true; 
                    }
                    if (importer.sRGBTexture) { importer.sRGBTexture = false; needsReimport = true; }
                    if (needsReimport) importer.SaveAndReimport();
                }
                
                // Don't reload the texture - just refresh the asset database
                // This avoids triggering callbacks that might reload our textures
                AssetDatabase.Refresh();
                
                // The material already has the correct texture reference
                // Just mark it as dirty so it saves properly
                if (data.TargetMaterial != null)
                {
                    EditorUtility.SetDirty(data.TargetMaterial);
                }
                
                Debug.Log($"Saved mask texture to: {path}");
            }
        }

        void CreateNewMaskTexture(EditableObjectData data)
        {
            string path = EditorUtility.SaveFilePanelInProject("Create Mask Texture", "MaskTexture", "png", "Choose location for mask texture");
            if (!string.IsNullOrEmpty(path))
            {
                int size = 1024;
                Texture2D newTexture = new Texture2D(size, size, TextureFormat.RGBA32, false);
                Color[] pixels = new Color[size * size];
                for (int i = 0; i < pixels.Length; i++)
                {
                    pixels[i] = Color.clear;
                }
                newTexture.SetPixels(pixels);
                newTexture.Apply();
                
                byte[] bytes = newTexture.EncodeToPNG();
                File.WriteAllBytes(path, bytes);
                AssetDatabase.ImportAsset(path);
                
                TextureImporter importer = AssetImporter.GetAtPath(path) as TextureImporter;
                if (importer != null)
                {
                    importer.isReadable = true;
                    importer.textureCompression = TextureImporterCompression.Uncompressed;
                    importer.sRGBTexture = false;
                    importer.SaveAndReimport();
                }
                
                data.MaskTexture = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
                data.MaskTexturePath = path;
                
                // Create editable and preview copies
                Color[] newPixels = data.MaskTexture.GetPixels();
                data.EditableTexture = new Texture2D(data.MaskTexture.width, data.MaskTexture.height, TextureFormat.RGBA32, false);
                data.EditableTexture.SetPixels(newPixels);
                data.EditableTexture.Apply();
                
                data.PreviewTexture = new Texture2D(data.MaskTexture.width, data.MaskTexture.height, TextureFormat.RGBA32, false);
                data.PreviewTexture.SetPixels(newPixels);
                data.PreviewTexture.Apply();
                
                // Update material
                if (data.TargetMaterial != null)
                {
                    data.TargetMaterial.SetTexture("_MaskMap", data.MaskTexture);
                    EditorUtility.SetDirty(data.TargetMaterial);
                }
            }
        }

        void ClearTexture(EditableObjectData data)
        {
            if (data.EditableTexture != null && data.PreviewTexture != null)
            {
                Color[] pixels = new Color[data.EditableTexture.width * data.EditableTexture.height];
                for (int i = 0; i < pixels.Length; i++)
                {
                    pixels[i] = Color.clear;
                }
                data.EditableTexture.SetPixels(pixels);
                data.EditableTexture.Apply();
                
                data.PreviewTexture.SetPixels(pixels);
                data.PreviewTexture.Apply();
                
                UpdateMaterialPreview(data);
            }
        }
        
        internal override void DrawGizmos(BrushTarget target, BrushSettings settings)
        {
            // Change brush color based on mode
            if (settings.isUserHoldingControl)
            {
                // Red color for erase mode when holding Control
                innerColor = new Color(1f, 0.2f, 0.2f, 0.9f);
                outerColor = new Color(1f, 0.3f, 0.3f, 0.35f);
            }
            else if (currentChannel == ChannelMode.Eraser)
            {
                // Dark red for full eraser mode
                innerColor = new Color(0.8f, 0.1f, 0.1f, 0.9f);
                outerColor = new Color(0.8f, 0.2f, 0.2f, 0.35f);
            }
            else
            {
                // Color based on selected channel for paint mode
                switch (currentChannel)
                {
                    case ChannelMode.Red:
                        innerColor = new Color(1f, 0.3f, 0.3f, 0.9f);
                        outerColor = new Color(1f, 0.4f, 0.4f, 0.35f);
                        break;
                    case ChannelMode.Green:
                        innerColor = new Color(0.3f, 1f, 0.3f, 0.9f);
                        outerColor = new Color(0.4f, 1f, 0.4f, 0.35f);
                        break;
                    case ChannelMode.Blue:
                        innerColor = new Color(0.3f, 0.3f, 1f, 0.9f);
                        outerColor = new Color(0.4f, 0.4f, 1f, 0.35f);
                        break;
                    case ChannelMode.Alpha:
                        innerColor = new Color(0.8f, 0.8f, 0.8f, 0.9f);
                        outerColor = new Color(0.9f, 0.9f, 0.9f, 0.35f);
                        break;
                    default:
                        // Default color
                        UpdateBrushGizmosColor();
                        break;
                }
            }
            
            // Draw the brush with the appropriate color
            foreach (PolyRaycastHit hit in target.raycastHits)
                PolyHandles.DrawBrush(hit.position, hit.normal, settings, target.localToWorldMatrix, innerColor, outerColor);
        }
        
        internal override void RegisterUndo(BrushTarget brushTarget)
        {
            // Register undo on the in-memory editable texture using our undo record
            if (!m_EditableObjectsData.TryGetValue(brushTarget.editableObject, out EditableObjectData data))
                return;
                
            if (data.EditableTexture != null && data.UndoRecord != null)
            {
                // Record the current state before the stroke
                data.UndoRecord.RecordState(data.EditableTexture);
                
                // Register the undo record with Unity's undo system
                Undo.RegisterCompleteObjectUndo(data.UndoRecord, UndoMessage);
            }
            
            base.RegisterUndo(brushTarget);
        }
        
        internal override void UndoRedoPerformed(List<GameObject> modified)
        {
            // When undo/redo happens, restore textures from the undo record
            foreach (var kvp in m_EditableObjectsData)
            {
                var data = kvp.Value;
                
                // Restore from the undo record (which Unity has modified via undo/redo)
                if (data.UndoRecord != null && data.EditableTexture != null)
                {
                    data.UndoRecord.RestoreState(data.EditableTexture);
                    
                    // Also update preview texture to match
                    if (data.PreviewTexture != null)
                    {
                        data.PreviewTexture.SetPixels(data.EditableTexture.GetPixels());
                        data.PreviewTexture.Apply();
                    }
                    
                    // Update the material preview
                    UpdateMaterialPreview(data);
                    
                    // Mark as having unsaved changes and reset the timer
                    m_HasUnsavedChanges = true;
                    m_LastStrokeTime = Time.realtimeSinceStartup;
                    
                    // If we're in OnIdle mode, this will trigger a save after the idle time
                    // For other modes, the user needs to manually save or paint another stroke
                }
            }
            
            base.UndoRedoPerformed(modified);
        }
    }
}