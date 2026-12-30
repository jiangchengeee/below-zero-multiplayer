namespace BelowZeroMultiplayer
{
    public partial class Plugin
    {
        public static bool InPlaceTool;

        public static void NotifyLocalItemPicked(Pickupable p)
        {
            if (_instance != null) _instance.Items.NotifyLocalItemPicked(p);
        }

        public static void NotifyLocalItemDropped(Pickupable p)
        {
            if (_instance != null) _instance.Items.NotifyLocalItemDropped(p);
        }

        internal static void NotifyLocalBreakableBroken(BreakableResource resource)
        {
            if (_instance != null) _instance.Items.NotifyLocalBreakableBroken(resource);
        }
    }
}
