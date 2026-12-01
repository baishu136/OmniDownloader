#define D2D_INPUT_COUNT 1
#define D2D_INPUT0_COMPLEX
#define D2D_REQUIRES_SCENE_POSITION
#include <d2d1effecthelpers.hlsli>
float4 SampleMap; // window origin relative to monitor in physical px; sample scale
float4 Tuning; // output scale, physical desktop dot pitch, dark, color
float2 DesktopOrigin; // physical client origin in the shared virtual desktop
float3 background(float2 desktopPoint){return D2DSampleInputAtPosition(0,(desktopPoint-DesktopOrigin+SampleMap.xy)*SampleMap.zw).rgb;}
D2D_PS_ENTRY(main)
{
    float2 pixel=D2DGetScenePosition().xy;
    float2 desktop=DesktopOrigin+pixel;
    float pitch=Tuning.y;
    float2 cell=(floor(desktop/pitch)+.5)*pitch;
    float3 color=background(cell);
    float brightness=dot(color,float3(.2126,.7152,.0722));
    float coverage=lerp(1-brightness,brightness,Tuning.z);
    float radius=pitch*.55*sqrt(saturate(coverage));
    float distance=length(desktop-cell);
    float dots=1-smoothstep(radius-.7,radius+.7,distance);
    float3 paper=lerp(float3(1,1,1),float3(0,0,0),Tuning.z);
    float3 ink=lerp(1-paper,color,Tuning.w);
    return float4(lerp(paper,ink,dots),1);
}
