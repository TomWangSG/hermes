using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using MudBlazor;

namespace Hermes.Tests;

/// <summary>
/// Wraps a component under test in the MudBlazor providers the real layout supplies.
/// </summary>
/// <remarks>
/// <para>
/// MudDialog and MudSelect create popovers on initialise and throw
/// <c>"Missing &lt;MudPopoverProvider /&gt;"</c> without one in the tree.
/// </para>
/// <para>
/// bUnit's <c>RenderTree.Add&lt;T&gt;()</c> only accepts components exposing
/// <c>ChildContent</c> or <c>Body</c>, and the Mud providers expose neither — hence this
/// wrapper. Written in C# rather than Razor because the test project uses the plain SDK
/// and does not compile <c>.razor</c> files.
/// </para>
/// </remarks>
public sealed class MudProviders : ComponentBase
{
    [Parameter]
    public RenderFragment? ChildContent { get; set; }

    protected override void BuildRenderTree(RenderTreeBuilder builder)
    {
        builder.OpenComponent<MudPopoverProvider>(0);
        builder.CloseComponent();

        builder.OpenComponent<MudDialogProvider>(1);
        builder.CloseComponent();

        builder.OpenComponent<MudSnackbarProvider>(2);
        builder.CloseComponent();

        if (ChildContent is not null)
        {
            builder.AddContent(3, ChildContent);
        }
    }
}
