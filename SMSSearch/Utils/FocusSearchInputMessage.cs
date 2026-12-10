using CommunityToolkit.Mvvm.Messaging.Messages;

namespace SMS_Search.Utils
{
    public class FocusSearchInputMessage : ValueChangedMessage<bool>
    {
        public FocusSearchInputMessage(bool value) : base(value) { }
    }
}

