using UnityEngine;
using System.Collections.Generic;

namespace UnityEditor.Polybrush
{
    /// <summary>
    /// ScriptableObject to hold texture mask undo data for Unity's undo system
    /// </summary>
    [System.Serializable]
    internal class TextureMaskUndoData : ScriptableObject
    {
        [System.Serializable]
        public class TextureState
        {
            public string objectKey;
            public string texturePath;
            public byte[] pixelData;
            public int width;
            public int height;
            
            public TextureState() { }
            
            public TextureState(string key, string path, Texture2D texture)
            {
                objectKey = key;
                texturePath = path;
                if (texture != null)
                {
                    width = texture.width;
                    height = texture.height;
                    // Store as PNG bytes for better memory efficiency
                    pixelData = texture.EncodeToPNG();
                }
            }
            
            public void ApplyToTexture(Texture2D texture)
            {
                if (pixelData != null && texture != null)
                {
                    texture.LoadImage(pixelData);
                    texture.Apply();
                }
            }
        }
        
        // Use a List instead of Dictionary for proper serialization
        [SerializeField]
        public List<TextureState> textureStates = new List<TextureState>();
        
        public void RecordState(string key, string path, Texture2D texture)
        {
            // Remove any existing state for this key
            textureStates.RemoveAll(s => s.objectKey == key);
            // Add new state
            textureStates.Add(new TextureState(key, path, texture));
        }
        
        public void RestoreState(string key, Texture2D editableTexture, Texture2D previewTexture)
        {
            TextureState state = textureStates.Find(s => s.objectKey == key);
            if (state != null)
            {
                state.ApplyToTexture(editableTexture);
                state.ApplyToTexture(previewTexture);
                
                // Also restore to the actual asset if it exists
                if (!string.IsNullOrEmpty(state.texturePath))
                {
                    Texture2D assetTexture = AssetDatabase.LoadAssetAtPath<Texture2D>(state.texturePath);
                    if (assetTexture != null)
                    {
                        state.ApplyToTexture(assetTexture);
                        EditorUtility.SetDirty(assetTexture);
                        AssetDatabase.SaveAssets();
                    }
                }
            }
        }
    }
}