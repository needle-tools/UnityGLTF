using GLTF;
using GLTF.Schema;
using UnityEngine;

namespace UnityGLTF.Plugins
{
    internal static class AnimationPointerHelpers
    {
        private static readonly string[] MATERIAL_PROPERTY_COMPONENTS = {"x", "y", "z", "w"};
        private static readonly string[] MATERIAL_COLOR_PROPERTY_COMPONENTS = {"r", "g", "b", "a"};

        /// <param name="getStaticValue">Returns the static value of a glTF material property (path relative to the material) or null.
        /// Used for properties that are combined into one Unity property, when only one of them is animated.</param>
        internal static bool BuildImportMaterialAnimationPointerData(string pointerPath, MaterialPropertiesRemapper remapper, Material material,
            string gltfProperty, AttributeAccessor accessor, out AnimationPointerData pointerData, System.Func<string, float[]> getStaticValue = null)
        {
            var valueType = accessor.AccessorId.Value.Type;
            pointerData = new AnimationPointerData();
            pointerData.primaryPath = pointerPath;
            pointerData.primaryData = accessor;
            
            if (!remapper.GetUnityPropertyName(material, gltfProperty, out string unityPropertyName,
                    out MaterialPointerPropertyMap propertyMap, out bool isSecondaryGltfProperty))
                return false;

            pointerData.primaryProperty = propertyMap.GltfPropertyName;
            pointerData.secondaryProperty = propertyMap.GltfSecondaryPropertyName;
                        
            if (propertyMap.CombinePrimaryAndSecondaryOnImport)
            {
                if (propertyMap.CombinePrimaryAndSecondaryDataFunction == null)
                    return false;
                pointerData.secondaryPath = propertyMap.GltfSecondaryPropertyName;
                if (getStaticValue != null)
                {
                    pointerData.primaryStaticValue = getStaticValue(propertyMap.GltfPropertyName);
                    pointerData.secondaryStaticValue = getStaticValue(propertyMap.GltfSecondaryPropertyName);
                }
            }

            var pointerDataCopy = pointerData;

            int primaryComponentCount = valueType.ComponentCount();
            
            if (propertyMap.CombineComponentResult != MaterialPointerPropertyMap.CombineResultType.SameAsPrimary)
            {
                valueType = propertyMap.OverrideCombineResultType;
            }
            
            if (isSecondaryGltfProperty)
            {
                pointerData.primaryPath = "";
                pointerData.primaryData = null;
                pointerData.secondaryPath = pointerPath;
                pointerData.secondaryData = accessor;
            }
            
            switch (valueType)
            {
                case GLTFAccessorAttributeType.SCALAR:
                    pointerData.unityPropertyNames = GetAnimationChannelProperties(unityPropertyName, 1, isSecondaryGltfProperty ? 1 : 0 );
                    pointerData.importAccessorContentConversion = (data, frame) => MaterialValueConversion(frame, primaryComponentCount, propertyMap, pointerDataCopy);
                    break;
                case GLTFAccessorAttributeType.VEC2:
                    pointerData.unityPropertyNames = GetAnimationChannelProperties(unityPropertyName, 2, isSecondaryGltfProperty ? 2 : 0);
                    pointerData.importAccessorContentConversion = (data, frame) => MaterialValueConversion(frame, primaryComponentCount, propertyMap, pointerDataCopy);
                    break;
                case GLTFAccessorAttributeType.VEC3:
                    pointerData.unityPropertyNames = GetAnimationChannelProperties(unityPropertyName, 3, isColor: propertyMap.IsColor);
                    pointerData.importAccessorContentConversion = (data, frame) => MaterialValueConversion(frame, primaryComponentCount, propertyMap, pointerDataCopy);
                    break;
                case GLTFAccessorAttributeType.VEC4:
                    pointerData.unityPropertyNames = GetAnimationChannelProperties(unityPropertyName, 4, isColor: propertyMap.IsColor);
                    pointerData.importAccessorContentConversion = (data, frame) => MaterialValueConversion(frame, primaryComponentCount, propertyMap, pointerDataCopy);
                    break;
                default:
                    return false;
            }

            return true;
        }
        
        internal static string[] GetAnimationChannelProperties(string propertyName, int componentCount, int componentOffset = 0, bool isColor = false)
        {
            var result = new string[ componentCount];
            if (componentCount == 1)
            {
                result[0] = $"material.{propertyName}";
                return result;
            }

            for (int iComponent = 0; iComponent < componentCount; iComponent++)
            {
                if (isColor)
                    result[iComponent] = $"material.{propertyName}.{MATERIAL_COLOR_PROPERTY_COMPONENTS[iComponent+componentOffset]}";
                else
                    result[iComponent] = $"material.{propertyName}.{MATERIAL_PROPERTY_COMPONENTS[iComponent+componentOffset]}";
            }
            
            return result;
        }
        
        /// <summary>
        /// Converts the glTF values of one keyframe to the values of the Unity property.
        /// Values are read as they are stored in glTF (colors are linear), combined with the secondary property if the map
        /// combines two glTF properties into one Unity property (in linear space, e.g. emissiveFactor × emissiveStrength), and
        /// then gamma-encoded once for sRGB color properties, which Unity converts back to linear when it animates them.
        /// A property that isn't animated uses its static value from the file.
        /// </summary>
        internal static float[] MaterialValueConversion(int index, int componentCount, MaterialPointerPropertyMap map, AnimationPointerData pointerData)
        {
            int resultComponentCount = componentCount;
            if (map.CombineComponentResult == MaterialPointerPropertyMap.CombineResultType.Override)
            {
                resultComponentCount = map.OverrideCombineResultType.ComponentCount();
            }

            var primary = pointerData.primaryData != null
                ? ReadComponents(pointerData.primaryData, index)
                : pointerData.primaryStaticValue;
            if (primary == null) primary = new float[0];

            float[] result;
            if (map.CombinePrimaryAndSecondaryOnImport && map.CombinePrimaryAndSecondaryDataFunction != null)
            {
                var secondary = pointerData.secondaryData != null
                    ? ReadComponents(pointerData.secondaryData, index)
                    : pointerData.secondaryStaticValue;
                if (secondary == null) secondary = new float[0];

                result = map.CombinePrimaryAndSecondaryDataFunction(primary, secondary, resultComponentCount);
            }
            else
                result = primary;

            if (map.PropertyType == MaterialPointerPropertyMap.PropertyTypeOption.SRGBColor)
            {
                // rgb only, alpha is linear
                for (int i = 0; i < result.Length && i < 3; i++)
                    result[i] = Mathf.LinearToGammaSpace(result[i]);
            }

            return result;
        }

        /// <summary>The components of one element of a float accessor, null if the accessor doesn't contain floats</summary>
        private static float[] ReadComponents(AttributeAccessor accessor, int index)
        {
            var content = accessor.AccessorContent;
            switch (accessor.AccessorId.Value.Type)
            {
                case GLTFAccessorAttributeType.SCALAR:
                    return content.AsFloats == null ? null : new[] { content.AsFloats[index] };
                case GLTFAccessorAttributeType.VEC2:
                    if (content.AsFloat2s == null) return null;
                    var v2 = content.AsFloat2s[index];
                    return new[] { v2.x, v2.y };
                case GLTFAccessorAttributeType.VEC3:
                    if (content.AsFloat3s == null) return null;
                    var v3 = content.AsFloat3s[index];
                    return new[] { v3.x, v3.y, v3.z };
                case GLTFAccessorAttributeType.VEC4:
                    if (content.AsFloat4s == null) return null;
                    var v4 = content.AsFloat4s[index];
                    return new[] { v4.x, v4.y, v4.z, v4.w };
                default:
                    return null;
            }
        }
    }    
    
}