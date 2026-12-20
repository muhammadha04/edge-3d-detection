// Depth-only shell for the "Solid" box look (menu "Box look"): drawn just before the transparent queue, it writes each
// box's faces into the depth buffer without colour. The box edges and faces drawn afterwards (QD3D_UnlitTransparent,
// ZTest LEqual) are then hidden behind any nearer box, and a box hides its own back edges, so boxes read as solid
// objects and never show through each other.
Shader "QuestDetect3D/Depth Only"
{
    SubShader
    {
        Tags { "Queue" = "Transparent-1" "RenderType" = "Transparent" "IgnoreProjector" = "True" }
        ZWrite On
        ZTest LEqual
        Cull Off // face winding of the box mesh is not guaranteed; LEqual keeps the nearest face either way
        ColorMask 0

        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing
            #include "UnityCG.cginc"

            struct appdata
            {
                float4 vertex : POSITION;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct v2f
            {
                float4 pos : SV_POSITION;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            v2f vert (appdata v)
            {
                v2f o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(v2f, o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                o.pos = UnityObjectToClipPos(v.vertex);
                return o;
            }

            fixed4 frag (v2f i) : SV_Target
            {
                return 0;
            }
            ENDCG
        }
    }
}
