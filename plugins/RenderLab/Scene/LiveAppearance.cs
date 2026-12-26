using System.Text.Json;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;

namespace RenderLab.Scene;

internal static class LiveAppearance
{
    private sealed record Part(int slot, string key, uint mask, string?[] materials, int[] stains,
        string[]? shapes, string[]? attributes);
    private sealed record Rig(string key, int parent, int joint);
    private sealed record GlassesPart(int slot, int id, int variant, int[] stains);

    private static string? Key(string path, string ext)
    {
        path = path.ToLowerInvariant();
        return path.Length <= 240 && path.StartsWith("chara/",StringComparison.Ordinal) &&
               path.EndsWith(ext,StringComparison.Ordinal) && !path.Contains("..",StringComparison.Ordinal) &&
               path.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '_' or '-' or '.') ? path : null;
    }

    private static bool Name(string s) => s.Length is >0 and <=40 &&
        s.All(c => char.IsAsciiLetterOrDigit(c) || c=='_');

    public static unsafe CrowdVisorFlags ReadVisorFlags(
        CharacterBase* character,
        DrawDataContainer* drawData = null,
        bool facingCamera = false)
    {
        var flags = CrowdVisorFlags.None;
        if (character != null)
        {
            var state = character->StateFlags;
            if (character->VisorToggled) flags |= CrowdVisorFlags.VisorToggled;
            if (character->IsChangingVisor) flags |= CrowdVisorFlags.VisorChanging;
            if (character->HideVieraEars) flags |= CrowdVisorFlags.VieraEarsHidden;
            if (character->VieraEarsChanging) flags |= CrowdVisorFlags.VieraEarsChanging;
            if (character->HasUmbrella) flags |= CrowdVisorFlags.HasUmbrella;
            if ((state & CharacterBase.StateFlag.ReaperEyes) != 0) flags |= CrowdVisorFlags.ReaperEyes;
            if ((state & CharacterBase.StateFlag.Stealth) != 0) flags |= CrowdVisorFlags.Stealth;
            if (character->IsCoveredFromRain) flags |= CrowdVisorFlags.CoveredFromRain;
        }
        if (drawData != null)
        {
            if (drawData->IsVisorToggled) flags |= CrowdVisorFlags.VisorToggled;
            if (drawData->IsHatHidden) flags |= CrowdVisorFlags.HatHidden;
            if (drawData->IsWeaponHidden) flags |= CrowdVisorFlags.WeaponHidden;
            if (drawData->VieraEarsHidden) flags |= CrowdVisorFlags.VieraEarsHidden;
        }
        if (facingCamera) flags |= CrowdVisorFlags.FacingCamera;
        return flags;
    }

    // Only read the client-owned render handles. Never call path resolution
    // or load functions while the game is committing an equipment change.
    public static unsafe string? Copy(
        CharacterBase* character,
        Human* human = null,
        Weapon* weapon = null,
        DrawDataContainer* drawData = null)
    {
        if (character->SlotCount is <1 or >64 || character->Models == null) return null;
        var models = new List<Part>();
        for (int i=0;i<character->SlotCount;++i)
        {
            var model=character->Models[i];
            if (model == null || model->ModelResourceHandle == null) continue;
            var key=Key(model->ModelResourceHandle->ResourceHandle.FileName.ToString(),".mdl");
            if (key is null) continue;
            int count=model->MaterialCount;
            var materials = count is >=1 and <=64 && model->Materials != null ? new string?[count] : [];
            for (int j=0;j<materials.Length;++j)
            {
                var material=model->Materials[j];
                if (material != null && material->MaterialResourceHandle != null)
                    materials[j]=Key(material->MaterialResourceHandle->DefaultResourceHandle.ResourceHandle.FileName.ToString(),".mtrl");
            }
            // Use the already resolved Human slot data. GetDyeForSlot is a
            // native virtual call and is not safe from a Framework update.
            EquipmentModelId equipment=human==null?default:i switch
            {
                0=>human->Head,1=>human->Top,2=>human->Arms,3=>human->Legs,4=>human->Feet,
                5=>human->Ear,6=>human->Neck,7=>human->Wrist,8=>human->RFinger,9=>human->LFinger,
                _=>default,
            };
            var resource=model->ModelResourceHandle;
            List<string>? shapes=null, attributes=null;
            if (resource->Shapes.Count is >0 and <=128)
            {
                shapes=[];
                foreach (var entry in resource->Shapes)
                    if (entry.Item2 is >=0 and <32 && (model->EnabledShapeKeyIndexMask&(1u<<entry.Item2))!=0 &&
                        entry.Item1.Value!=null && Name(entry.Item1.ToString()) )
                        shapes.Add(entry.Item1.ToString());
            }
            if (resource->Attributes.Count is >0 and <=128)
            {
                attributes=[];
                foreach (var entry in resource->Attributes)
                    if (entry.Item2 is >=0 and <32 && (model->EnabledAttributeIndexMask&(1u<<entry.Item2))!=0 &&
                        entry.Item1.Value!=null && Name(entry.Item1.ToString()))
                        attributes.Add(entry.Item1.ToString());
            }
            models.Add(new(i,key,model->EnabledAttributeIndexMask,materials,
                weapon!=null?[weapon->Stain0,weapon->Stain1]:[equipment.Stain0,equipment.Stain1],
                shapes?.ToArray(),attributes?.ToArray()));
        }
        if (models.Count==0) return null;
        var rigs = new List<Rig>();
        string? rootRig=null;
        var skeleton=character->Skeleton;
        if (skeleton != null && skeleton->PartialSkeletons != null && skeleton->SkeletonResourceHandles != null &&
            skeleton->PartialSkeletonCount is >=1 and <=32)
        {
            var baseHandle=skeleton->SkeletonResourceHandles[0];
            if (baseHandle!=null)
                rootRig=Key(baseHandle->DefaultResourceHandle.ResourceHandle.FileName.ToString(),".sklb");
            for (int i=1;i<skeleton->PartialSkeletonCount;++i)
            {
                var handle=skeleton->SkeletonResourceHandles[i];
                if (handle == null) continue;
                var key=Key(handle->DefaultResourceHandle.ResourceHandle.FileName.ToString(),".sklb");
                if (key != null)
                    rigs.Add(new(key,skeleton->PartialSkeletons[i].ConnectedParentBoneIndex,skeleton->PartialSkeletons[i].ConnectedBoneIndex));
            }
        }
        var modelType = character->GetModelType().ToString();
        var visorFlags = ReadVisorFlags(character, drawData);
        var visor = new
        {
            flags = (ushort)visorFlags,
            toggled = (visorFlags & CrowdVisorFlags.VisorToggled) != 0,
            changing = (visorFlags & CrowdVisorFlags.VisorChanging) != 0,
            hatHidden = (visorFlags & CrowdVisorFlags.HatHidden) != 0,
            weaponHidden = (visorFlags & CrowdVisorFlags.WeaponHidden) != 0,
            vieraEarsHidden = (visorFlags & CrowdVisorFlags.VieraEarsHidden) != 0,
            hasUmbrella = (visorFlags & CrowdVisorFlags.HasUmbrella) != 0,
        };
        if (human==null)
            return rootRig is null?null:JsonSerializer.Serialize(new {models,rootRig,rigs,modelType,visor});

        List<GlassesPart>? glasses = null;
        if (human->Glasses0.Id != 0 || human->Glasses1.Id != 0)
        {
            glasses = new(2);
            if (human->Glasses0.Id != 0)
                glasses.Add(new(0, human->Glasses0.Id, human->Glasses0.Variant, [human->Glasses0.Stain0, human->Glasses0.Stain1]));
            if (human->Glasses1.Id != 0)
                glasses.Add(new(1, human->Glasses1.Id, human->Glasses1.Variant, [human->Glasses1.Stain0, human->Glasses1.Stain1]));
        }

        var buffer=human->CustomizeParameterTypedCBuffer.TryGetBuffer();
        var decalBuffer = human->DecalColorTypedCBuffer.TryGetBuffer();
        var d=human->Customize;
        var palette=new {
            race=(int)d.Race,
            tribe=(int)d.Tribe,
            sex=(int)d.Sex,
            bodyType=(int)d.BodyType,
            height=(int)d.Height,
            face=(int)d.Face,
            hairstyle=(int)d.Hairstyle,
            skin=(int)d.SkinColor,
            hair=(int)d.HairColor,
            highlights=(int)d.HighlightsColor,
            useHighlights=d.Highlights,
            leftEye=(int)d.EyeColorLeft,
            rightEye=(int)d.EyeColorRight,
            option=(int)d.TattooColor,
            eyebrows=(int)d.Eyebrows,
            eyeShape=(int)d.EyeShape,
            smallIris=d.SmallIris,
            facialFeatures=(int)d[0x0C],
            nose=(int)d.Nose,
            jaw=(int)d.Jaw,
            mouth=(int)d.Mouth,
            lipstick=d.Lipstick,
            lipColor=(int)d.LipColorFurPattern,
            muscleMass=(int)d.MuscleMass,
            tailShape=(int)d.TailShape,
            bustSize=(int)d.BustSize,
            facePaint=(int)d.FacePaint,
            facePaintColor=(int)d.FacePaintColor,
            facePaintReversed=d.FacePaintReversed,
            legacyTattoo=d.LegacyTattoo,
            raceSexId=(int)human->RaceSexId,
            hairId=(int)human->HairId,
            faceId=(int)human->FaceId,
            tailEarId=(int)human->TailEarId,
        };
        static float[]? Color(float x,float y,float z)
            => float.IsFinite(x) && float.IsFinite(y) && float.IsFinite(z) ?
                [MathF.Round(Math.Clamp(x,0,4),4),MathF.Round(Math.Clamp(y,0,4),4),MathF.Round(Math.Clamp(z,0,4),4)] : null;
        static float[]? Color4(float x,float y,float z,float w)
            => float.IsFinite(x) && float.IsFinite(y) && float.IsFinite(z) && float.IsFinite(w) ?
                [MathF.Round(Math.Clamp(x,0,4),4),MathF.Round(Math.Clamp(y,0,4),4),MathF.Round(Math.Clamp(z,0,4),4),MathF.Round(Math.Clamp(w,0,4),4)] : null;
        if (buffer.IsEmpty)
            return JsonSerializer.Serialize(new {models,rootRig,rigs,modelType,visor,glasses,palette});
        var c=buffer[0];
        float[]? decal = decalBuffer.IsEmpty
            ? null
            : Color4(decalBuffer[0].X, decalBuffer[0].Y, decalBuffer[0].Z, decalBuffer[0].W);
        var colors=new {
            skin=Color(c.SkinColor.X,c.SkinColor.Y,c.SkinColor.Z),
            lip=Color4(c.LipColor.X,c.LipColor.Y,c.LipColor.Z,c.LipColor.W),
            option=Color(c.OptionColor.X,c.OptionColor.Y,c.OptionColor.Z),
            hair=Color(c.MainColor.X,c.MainColor.Y,c.MainColor.Z),
            highlights=Color(c.MeshColor.X,c.MeshColor.Y,c.MeshColor.Z),
            leftEye=Color(c.LeftColor.X,c.LeftColor.Y,c.LeftColor.Z),
            rightEye=Color(c.RightColor.X,c.RightColor.Y,c.RightColor.Z),
            decal,
        };
        return JsonSerializer.Serialize(new {models,rootRig,rigs,modelType,visor,glasses,colors,palette});
    }
}
