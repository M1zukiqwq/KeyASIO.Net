using KeyAsio.Core.Audio.Caching;
using KeyAsio.Core.Audio.SampleProviders;
using KeyAsio.Core.Audio.SampleProviders.BalancePans;
using NAudio.Wave;

namespace KeyAsio.Core.Audio.Utils;

public static class RecyclableSampleProviderFactory
{
    public static void AddCachedEffect(this IMixingSampleProvider mixer, CachedAudio audio,
        float volume, float balance, BalanceMode mode, long keyDown = 0)
    {
        var format = audio.WaveFormat;
        if (mixer is QueueMixingSampleProvider queue && format.BitsPerSample == 16 && format.Channels == 2 &&
            mixer.WaveFormat.Channels == 2 && mixer.WaveFormat.SampleRate == format.SampleRate &&
            mode is BalanceMode.ProMixFocus or BalanceMode.Off)
        {
            var effect = CachedEffect.Rent(audio, mixer.WaveFormat, volume, mode == BalanceMode.Off ? 0 : balance);
            queue.AddMixerInput(effect, keyDown);
            return;
        }

        var source = RentBalanceProvider(RentVolumeProvider(RentCacheProvider(audio), volume), balance, mode);
        AddEffect(mixer, source, keyDown);
    }

    public static void AddEffect(this IMixingSampleProvider mixer, ISampleProvider source, long keyDown)
    {
        if (mixer is QueueMixingSampleProvider queue)
            queue.AddMixerInput(source, keyDown);
        else
            mixer.AddMixerInput(source);
    }

    public static EnhancedVolumeSampleProvider RentVolumeProvider(ISampleProvider source, float volume)
    {
        var provider = SharedPool<EnhancedVolumeSampleProvider>.Rent();
        provider.Source = source;
        provider.Volume = volume;
        return provider;
    }

    public static ProfessionalBalanceProvider RentBalanceProvider(ISampleProvider source, float balance, BalanceMode mode)
    {
        var provider = SharedPool<ProfessionalBalanceProvider>.Rent();
        provider.Source = source;
        provider.Mode = mode;
        provider.Balance = balance;
        return provider;
    }

    public static LoopSampleProvider RentLoopProvider(CachedAudioProvider source)
    {
        var provider = SharedPool<LoopSampleProvider>.Rent();
        provider.Source = source;
        return provider;
    }

    public static CachedAudioProvider RentCacheProvider(CachedAudio cachedAudio)
    {
        var provider = SharedPool<CachedAudioProvider>.Rent();
        provider.Initialize(cachedAudio);
        return provider;
    }

    public static void Return(EnhancedVolumeSampleProvider provider)
    {
        SharedPool<EnhancedVolumeSampleProvider>.Return(provider);
    }

    public static void Return(ProfessionalBalanceProvider provider)
    {
        SharedPool<ProfessionalBalanceProvider>.Return(provider);
    }

    public static void Return(LoopSampleProvider provider)
    {
        SharedPool<LoopSampleProvider>.Return(provider);
    }

    public static void Return(CachedAudioProvider provider)
    {
        SharedPool<CachedAudioProvider>.Return(provider);
    }
}
