#define D2D_INPUT_COUNT 1
#define D2D_INPUT0_COMPLEX
#define D2D_REQUIRES_SCENE_POSITION
#include <d2d1effecthelpers.hlsli>
float4 SampleMap; // client origin relative to monitor, source scale
float4 DotGeometry; // physical pitch, maximum radius, luma exponent, physical AA
float4 GrayPalette; // paper, shadow dot, highlight dot, global mask opacity
float MaskGray;
float2 DesktopOrigin;
D2D_PS_ENTRY(main)
{
    float2 desktop=DesktopOrigin+D2DGetScenePosition().xy;
    float2 cell=(floor(desktop/DotGeometry.x)+.5)*DotGeometry.x;
    float3 source=D2DSampleInputAtPosition(0,(cell-DesktopOrigin+SampleMap.xy)*SampleMap.zw).rgb;
    float brightness=saturate(dot(source,float3(.2126,.7152,.0722)));
    float radius=DotGeometry.y*pow(saturate(1-brightness),DotGeometry.z);
    float aa=DotGeometry.w;
    // AA is entirely inside the maximum radius. Adjacent dots never connect,
    // including black input, fractional DPI and subpixel window movement.
    float coverage=(1-smoothstep(max(0,radius-aa),max(radius,.0001),length(desktop-cell)))*saturate(radius/aa);
    float ink=lerp(GrayPalette.y,GrayPalette.z,brightness);
    float gray=lerp(GrayPalette.x,ink,coverage);
    gray=lerp(gray,MaskGray,GrayPalette.w);
    return float4(gray,gray,gray,1);
}
