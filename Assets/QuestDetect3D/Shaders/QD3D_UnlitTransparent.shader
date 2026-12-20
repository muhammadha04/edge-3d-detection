// Unlit, vertex-coloured, alpha-blended shader for MR overlays (built-in pipeline, single-pass instanced stereo).
// Alpha channel is accumulated (One OneMinusSrcAlpha) so passthrough compositing sees the overlay opacity.
// Real-world occlusion (2026-12-20): materials with _Occlude = 1 (the 3D boxes and their labels) fade where the Quest
// depth map sees a real surface in front of them (walls, table, people, hands). EnvironmentDepthManager enables the
// global HARD_OCCLUSION / SOFT_OCCLUSION keyword (menu "Occlusion"); with neither keyword, or _Occlude = 0 (menu, HUD),
// nothing changes. Before the depth test each box point is moved _OcclusionOffset metres towards the eye (and optionally
// _EnvironmentDepthBias, relative), so the object a box wraps — which pokes out where the box runs 5-20 cm small — does
// not hide the box's own near edges. Calibrated on recorded depth (Tools/annotation/occlusion_check.py, 2026-12-20):
// 15 cm absolute, 0 relative → 10 % of near edges hidden by their own chair, 2 % drawn through other surfaces.
Shader "QuestDetect3D/Unlit Transparent"
{
    Properties
    {
        _Color ("Color", Color) = (1, 1, 1, 1)
        _Occlude ("Occluded by real surfaces (0/1)", Float) = 0
        _EnvironmentDepthBias ("Environment depth bias (relative)", Float) = 0
        _OcclusionOffset ("Occlusion offset towards the eye (m)", Float) = 0.15
    }

    SubShader
    {
        Tags { "Queue" = "Transparent" "RenderType" = "Transparent" "IgnoreProjector" = "True" }
        ZWrite Off
        Cull Off
        // Box edges lie on the faces that the "Solid" look writes into the depth buffer first; pull them forward a
        // little so they are not lost to depth precision.
        Offset -1, -1
        Blend SrcAlpha OneMinusSrcAlpha, One OneMinusSrcAlpha

        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.5
            #pragma multi_compile_instancing
            #pragma multi_compile _ HARD_OCCLUSION SOFT_OCCLUSION
            #include "UnityCG.cginc"
            #include "Packages/com.meta.xr.sdk.core/Shaders/EnvironmentDepth/BiRP/EnvironmentOcclusionBiRP.cginc"

            UNITY_INSTANCING_BUFFER_START(Props)
                UNITY_DEFINE_INSTANCED_PROP(fixed4, _Color)
            UNITY_INSTANCING_BUFFER_END(Props)

            float _Occlude;
            float _EnvironmentDepthBias;
            float _OcclusionOffset;

            struct appdata
            {
                float4 vertex : POSITION;
                fixed4 color : COLOR;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct v2f
            {
                float4 pos : SV_POSITION;
                fixed4 color : COLOR;
                META_DEPTH_VERTEX_OUTPUT(0)
                UNITY_VERTEX_INPUT_INSTANCE_ID
                UNITY_VERTEX_OUTPUT_STEREO
            };

            v2f vert (appdata v)
            {
                v2f o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(v2f, o);
                UNITY_TRANSFER_INSTANCE_ID(v, o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                o.pos = UnityObjectToClipPos(v.vertex);
                o.color = v.color * UNITY_ACCESS_INSTANCED_PROP(Props, _Color);
                META_DEPTH_INITIALIZE_VERTEX_OUTPUT(o, v.vertex);
            #if defined(HARD_OCCLUSION) || defined(SOFT_OCCLUSION)
                // test the point a little closer to the eye (see header)
                o.posWorld -= normalize(o.posWorld - _WorldSpaceCameraPos) * (_OcclusionOffset * _Occlude);
            #endif
                return o;
            }

            fixed4 frag (v2f i) : SV_Target
            {
                UNITY_SETUP_INSTANCE_ID(i);
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);
                fixed4 c = i.color;
                float visible = META_DEPTH_GET_OCCLUSION_VALUE(i, _EnvironmentDepthBias);
                c.a *= lerp(1.0, visible, _Occlude);
                return c;
            }
            ENDCG
        }
    }
}
