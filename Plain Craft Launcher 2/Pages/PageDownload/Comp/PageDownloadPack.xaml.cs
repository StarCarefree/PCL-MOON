namespace PCL;

public partial class PageDownloadPack
{
    public PageDownloadPack()
    {
        InitializeComponent();
    }

    public override void DetachForUnload()
    {
        Content?.DetachForUnload();
        base.DetachForUnload();
    }
}