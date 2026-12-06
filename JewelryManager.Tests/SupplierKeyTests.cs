using JewelryManager.Api.Features.Books;

namespace JewelryManager.Tests;

public class SupplierKeyTests
{
    [Theory]
    [InlineData("זהב כהן", "זהב כהן בע\"מ")]
    [InlineData("Gold Ltd", "gold")]
    [InlineData("  א.ב  גולד ", "אב גולד")]
    public void SameSupplier_WrittenDifferently_HasTheSameKey(string a, string b)
    {
        Assert.Equal(SupplierNames.Key(a), SupplierNames.Key(b));
    }

    [Fact]
    public void DifferentSuppliers_KeepDifferentKeys()
    {
        Assert.NotEqual(SupplierNames.Key("זהב כהן"), SupplierNames.Key("זהב לוי"));
    }

    [Fact]
    public void SuffixInsideAWord_IsNotStripped()
    {
        Assert.Equal("princess", SupplierNames.Key("Princess"));
    }
}
