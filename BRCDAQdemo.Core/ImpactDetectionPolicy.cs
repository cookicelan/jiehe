namespace BRCDAQdemo.Core
{
    // A build-time switch isolates the comparison release from normal production builds.
    public static class ImpactDetectionPolicy
    {
        public static bool Enabled
        {
            get
            {
#if DISABLE_DETR_FOR_COMPARISON
                return false;
#else
                return true;
#endif
            }
        }
    }
}
