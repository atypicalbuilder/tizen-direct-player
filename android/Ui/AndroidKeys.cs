using Android.Views;
using Ru7100.Core.Ui;

namespace Ru7100.Droid.Ui
{
    /// Android key codes to remote keys: the TV remote (D-pad, centre, Back, media, colour and channel keys) and, for
    /// the Mac emulator, the same keyboard map as the browser preview (preview/PreviewPage.cs: Space = PlayPause,
    /// P, K, S, [ ], N, M, I, Y, B, PageUp/PageDown). Keys mapped to None are left to the system (volume, mute, home,
    /// power, settings), so they keep working.
    public static class AndroidKeys
    {
        public static RemoteKey Map(Keycode code)
        {
            switch (code)
            {
                case Keycode.DpadUp:
                case Keycode.Numpad8:
                    return RemoteKey.Up;
                case Keycode.DpadDown:
                case Keycode.Numpad2:
                    return RemoteKey.Down;
                case Keycode.DpadLeft:
                case Keycode.Numpad4:
                    return RemoteKey.Left;
                case Keycode.DpadRight:
                case Keycode.Numpad6:
                    return RemoteKey.Right;
                case Keycode.DpadCenter:
                case Keycode.Enter:
                case Keycode.NumpadEnter:
                case Keycode.ButtonA:
                    return RemoteKey.Select;
                case Keycode.Back:
                case Keycode.Del:          // BackSpace, as on Tizen
                case Keycode.Escape:
                case Keycode.ButtonB:
                    return RemoteKey.Back;
                case Keycode.MediaPlayPause:
                case Keycode.Space:
                    return RemoteKey.PlayPause;
                case Keycode.MediaPlay:
                case Keycode.P:
                    return RemoteKey.Play;
                case Keycode.MediaPause:
                case Keycode.K:
                    return RemoteKey.Pause;
                case Keycode.MediaStop:
                case Keycode.S:
                    return RemoteKey.Stop;
                case Keycode.MediaRewind:
                case Keycode.LeftBracket:
                    return RemoteKey.Rewind;
                case Keycode.MediaFastForward:
                case Keycode.RightBracket:
                    return RemoteKey.FastForward;
                case Keycode.MediaNext:
                case Keycode.N:
                    return RemoteKey.Next;
                case Keycode.MediaPrevious:
                    return RemoteKey.Previous;
                case Keycode.Menu:
                case Keycode.M:
                    return RemoteKey.Menu;
                case Keycode.Info:
                case Keycode.Guide:
                case Keycode.I:
                    return RemoteKey.Info;
                case Keycode.ProgRed:
                    return RemoteKey.Red;
                case Keycode.ProgGreen:
                    return RemoteKey.Green;
                case Keycode.ProgYellow:
                case Keycode.Y:
                    return RemoteKey.Yellow;
                case Keycode.ProgBlue:
                case Keycode.B:
                    return RemoteKey.Blue;
                case Keycode.ChannelUp:
                case Keycode.PageUp:
                    return RemoteKey.ChannelUp;
                case Keycode.ChannelDown:
                case Keycode.PageDown:
                    return RemoteKey.ChannelDown;
                case Keycode.Num0: case Keycode.Numpad0: return RemoteKey.Digit0;
                case Keycode.Num1: case Keycode.Numpad1: return RemoteKey.Digit1;
                case Keycode.Num2: return RemoteKey.Digit2;
                case Keycode.Num3: case Keycode.Numpad3: return RemoteKey.Digit3;
                case Keycode.Num4: return RemoteKey.Digit4;
                case Keycode.Num5: case Keycode.Numpad5: return RemoteKey.Digit5;
                case Keycode.Num6: return RemoteKey.Digit6;
                case Keycode.Num7: case Keycode.Numpad7: return RemoteKey.Digit7;
                case Keycode.Num8: return RemoteKey.Digit8;
                case Keycode.Num9: case Keycode.Numpad9: return RemoteKey.Digit9;
                default:
                    return RemoteKey.None;
            }
        }
    }
}
