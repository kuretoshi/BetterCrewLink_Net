using TanukiBCL.VoiceProbe.GameMemory;
namespace TanukiBCL.VoiceProbe;

public sealed record VoiceStoneDictionaryView(VoiceStoneDictionaryData Dictionary, bool Editable, bool Shared, string Message);
public static class VoiceStoneDictionaryAccess
{
    public static bool Editable(AmongUsState? state) => state is null || state.GameState is not (GameState.Lobby or GameState.Tasks or GameState.Discussion) || state.IsHost;
    public static VoiceStoneDictionaryView Read(AmongUsState? state)
    {
        bool editable = Editable(state), shared = state != null && state.GameState is GameState.Lobby or GameState.Tasks or GameState.Discussion;
        var room = shared ? NosAddonLink.Shared.RoomDictionary : null;
        if (VoiceStoneDictionaryStore.ValidRoom(room) && room!.Value.GetProperty("ready").GetBoolean())
            return new(VoiceStoneDictionaryStore.ForRoom(room), editable, shared, editable ? "ホストとして部屋の辞書を編集しています。" : "ホストから共有された辞書です（閲覧のみ）。");
        if (shared && !editable) return new(VoiceStoneDictionaryStore.Empty, false, true, "ホストの辞書の同期を待っています。アドオンが対応版か確認してください。");
        return new(VoiceStoneDictionaryStore.Current.Load(), editable, shared, shared ? "保存した辞書は対応アドオンから部屋へ同期されます。" : "次にホストになる部屋の辞書を準備できます。");
    }
    public static VoiceStoneDictionaryData Save(AmongUsState? state, VoiceStoneDictionaryData value)
    {
        if (!Editable(state)) throw new InvalidOperationException("部屋の辞書を編集できるのはホストだけです。");
        return VoiceStoneDictionaryStore.Current.Save(value);
    }
}
