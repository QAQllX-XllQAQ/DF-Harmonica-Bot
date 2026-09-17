namespace DFHarmonicaBot.Models
{
    public class MidiInputModel
    {
        public string DeviceName { get; private set; }

        public MidiInputModel(string deviceName)
        {
            DeviceName = deviceName;
        }

        public override string ToString()
        {
            return DeviceName;
        }
    }
}
