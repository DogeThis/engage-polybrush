using UnityEngine;

namespace UnityEditor.Polybrush
{
    /// <summary>
    /// Holds texture painting data for undo/redo operations
    /// </summary>
    [System.Serializable]
    internal class TexturePaintUndoRecord : ScriptableObject
    {
        [SerializeField] public byte[] textureData;
        [SerializeField] public int width;
        [SerializeField] public int height;
        [SerializeField] public TextureFormat format;
        
        public void RecordState(Texture2D texture)
        {
            if (texture != null)
            {
                width = texture.width;
                height = texture.height;
                format = texture.format;
                textureData = texture.GetRawTextureData();
            }
        }
        
        public void RestoreState(Texture2D texture)
        {
            if (texture != null && textureData != null)
            {
                texture.LoadRawTextureData(textureData);
                texture.Apply();
            }
        }
    }
}