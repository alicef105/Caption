using iLearn.Navigation;
using iLearn.Notifications;
using iLearn.ViewModels;
using Xunit;

namespace iLearn.Tests.Navigation;

public sealed class ShellViewModelTests
{
    [Fact]
    public void ExternalNavigation_UpdatesSelectedNavigationItem()
    {
        var navigation = new NavigationService();
        var viewModel = new ShellViewModel(navigation, new NotificationService());

        navigation.NavigateTo(AppRoute.Media);

        Assert.Equal(AppRoute.Media, viewModel.CurrentRoute);
        Assert.Equal("课程录播", viewModel.CurrentRouteTitle);
        Assert.Equal(4, viewModel.Items.Count);
        Assert.True(viewModel.Items.Single(item => item.Route == AppRoute.Courses).IsSelected);
    }
}
