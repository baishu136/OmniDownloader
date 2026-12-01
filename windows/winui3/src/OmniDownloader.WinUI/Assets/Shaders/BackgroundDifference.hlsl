Texture2D<float4> Current:register(t0);
Texture2D<float4> Previous:register(t1);
RWByteAddressBuffer Changed:register(u0);
cbuffer Dimensions:register(b0){uint Width;uint Height;uint Count;uint Padding;uint4 Regions[8];}
groupshared uint GroupChanged;
[numthreads(8,8,1)]
void main(uint3 pixel:SV_DispatchThreadID,uint index:SV_GroupIndex)
{
    if(index==0)GroupChanged=0;
    GroupMemoryBarrierWithGroupSync();
    bool relevant=Count==0;
    for(uint region=0;region<Count;region++)
        relevant=relevant||(all(pixel.xy>=Regions[region].xy)&&all(pixel.xy<Regions[region].zw));
    if(pixel.x<Width&&pixel.y<Height&&relevant)
    {
        float3 difference=abs(Current.Load(int3(pixel.xy,0)).rgb-Previous.Load(int3(pixel.xy,0)).rgb);
        if(max(difference.r,max(difference.g,difference.b))>1.5/255.0)InterlockedOr(GroupChanged,1);
    }
    GroupMemoryBarrierWithGroupSync();
    if(index==0&&GroupChanged!=0)Changed.InterlockedOr(0,1);
}
