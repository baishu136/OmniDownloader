#define D2D_INPUT_COUNT 1
#define D2D_INPUT0_COMPLEX
#define D2D_REQUIRES_SCENE_POSITION
#include <d2d1effecthelpers.hlsli>
float4 SampleMap; // window origin relative to monitor in physical px; sample scale
float4 Tuning; // output scale, physical desktop dot pitch, process-band width, corner radius
float2 DesktopOrigin; // physical client origin in the shared virtual desktop
float2 WindowSize; // physical output size, shared by the paper and process ring
float3 background(float2 desktopPoint){return D2DSampleInputAtPosition(0,(desktopPoint-DesktopOrigin+SampleMap.xy)*SampleMap.zw).rgb;}
D2D_PS_ENTRY(main)
{
    float2 pixel=D2DGetScenePosition().xy;
    float2 desktop=DesktopOrigin+pixel;
    float pitch=Tuning.y;
    float2 cell=(floor(desktop/pitch)+.5)*pitch;
    float3 color=background(cell);
    float brightness=dot(color,float3(.2126,.7152,.0722));
    // Source-space Rec.709 luma, independent of the application's theme.
    // The 3/4 power separates highlights while letting shadows join. A circle
    // reaches the square cell corners at pitch/sqrt(2); the AA guard removes
    // the final pinholes only near black, without changing the fixed lattice.
    float darkness=saturate(1-brightness);
    float root=sqrt(darkness);
    float aa=.8;
    float radius=pitch*.70710678*root*sqrt(root)+aa*smoothstep(.8,1,darkness);
    float distance=length(desktop-cell);
    float dots=(1-smoothstep(radius-aa,radius+aa,distance))*saturate(radius/aa);
    float value=1-dots;
    // One opaque pass. Only the narrow ring takes a second sample, from the
    // same shared filtered texture. Its outer stage is already grayscale;
    // original RGB and the external desktop never pass through the output.
    float2 edge=min(pixel,WindowSize-pixel)-2*Tuning.x;
    float2 corner=max(Tuning.w-edge,0);
    float inset=(corner.x>0&&corner.y>0)?Tuning.w-length(corner):min(edge.x,edge.y);
    if(inset<Tuning.z)
    {
        float phase=saturate(inset/max(Tuning.z,1));
        float gray=dot(background(desktop),float3(.2126,.7152,.0722));
        float analysis=lerp(gray,brightness,smoothstep(.18,.55,phase));
        value=lerp(analysis,value,smoothstep(.52,.96,phase));
        value=lerp(1,value,smoothstep(-aa,aa,inset));
    }
    return float4(value,value,value,1);
}
