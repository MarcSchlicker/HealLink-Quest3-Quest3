Shader "Custom/StereoSideBySide"
{
    Properties
    {
        _MainTex ("Side-by-side texture (L|R)", 2D) = "red" {}
        _FlipY ("Flip Y (0/1)", Float) = 0
        _Ipd ("Receiver IPD (m)", Float) = 0.063
    }
    SubShader
    {
        Tags { "Queue"="Geometry" "RenderType"="Opaque" }
        Cull Off
        Lighting Off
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
                float2 uv : TEXCOORD0;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct v2f
            {
                float4 pos : SV_POSITION;
                float2 uv : TEXCOORD0;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            sampler2D _MainTex;
            float _FlipY;
            float _Ipd;

            v2f vert (appdata v)
            {
                v2f o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(v2f, o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);   // as in your original; no TRANSFER line

                float eye = unity_StereoEyeIndex > 0.5 ? 1.0 : 0.0;

                float3 wp = mul(unity_ObjectToWorld, v.vertex).xyz;
                float3 camRight = normalize(UNITY_MATRIX_V[0].xyz);
                wp += camRight * (eye - 0.5) * _Ipd;
                o.pos = mul(UNITY_MATRIX_VP, float4(wp, 1));

                float2 uv = v.uv;
                if (_FlipY > 0.5) uv.y = 1.0 - uv.y;
                uv.x = clamp(uv.x, 0.002, 0.998) * 0.5 + eye * 0.5;
                o.uv = uv;
                return o;
            }

            fixed4 frag (v2f i) : SV_Target
            {
                return fixed4(tex2Dlod(_MainTex, float4(i.uv, 0, 0)).rgb, 1);
            }
            ENDCG
        }
    }
}