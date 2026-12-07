using LogisysOrgConverter.Logisys;

namespace LogisysOrgConverter.Tests;

public class AddressUpdateBranchNameTests
{
    [Fact]
    public void Keeps_the_city_when_that_branch_is_not_there()
    {
        Assert.Equal("New Delhi", OrganisationAddressUpdater.NextBranchName("New Delhi", ["Coimbatore"]));
    }

    [Fact]
    public void Numbers_the_branch_when_the_same_name_exists()
    {
        Assert.Equal(
            "New Delhi 1",
            OrganisationAddressUpdater.NextBranchName("New Delhi", ["Coimbatore", "New Delhi"]));
        Assert.Equal(
            "New Delhi 2",
            OrganisationAddressUpdater.NextBranchName("New Delhi", ["NEW DELHI", "New Delhi 1"]));
    }

    [Fact]
    public void Treats_extra_spaces_and_different_case_as_the_same_branch()
    {
        Assert.Equal("New Delhi 1", OrganisationAddressUpdater.NextBranchName("  New Delhi  ", ["new  delhi"]));
    }
}
