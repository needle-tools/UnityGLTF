using System;

namespace GLTF.Schema
{
    public class AnimationPointerData
    {
        public string[] unityPropertyNames;
        public Type targetType;
        public int[] targetNodeIds;
		
        public delegate float[] ImportValuesConversion(AnimationPointerData data, int index);
        public ImportValuesConversion importAccessorContentConversion;

        public string primaryPath = "";
        public string primaryProperty = "";
        
        public AttributeAccessor primaryData;
        
        public string secondaryPath = "";
        public string secondaryProperty = "";
        public AttributeAccessor secondaryData;

        /// <summary>
        /// Static values of the primary and secondary property in the file, for properties that are combined into one
        /// Unity property (e.g. emissiveFactor × emissiveStrength). Used when only one of them is animated. Null when unknown.
        /// </summary>
        public float[] primaryStaticValue;
        public float[] secondaryStaticValue;
    }

}