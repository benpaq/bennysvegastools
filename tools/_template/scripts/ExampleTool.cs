// Minimal VEGAS Pro (14+) script. VEGAS lists it under Tools > Scripting > ExampleTool.
using System.Windows.Forms;
using ScriptPortal.Vegas;

public class EntryPoint
{
    public void FromVegas(Vegas vegas)
    {
        MessageBox.Show("Hello from Benny's VEGAS Tools! Project has " + vegas.Project.Tracks.Count + " track(s).");
    }
}
