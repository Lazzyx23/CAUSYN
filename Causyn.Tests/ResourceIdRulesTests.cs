using System.Text.Json;
using Causyn.Engine;

namespace Causyn.Tests;

public class ResourceIdRulesTests
{
    [Theory]
    [InlineData("checkout", true)]
    [InlineData("orders-db", true)]
    [InlineData("service2", true)]
    [InlineData("order_db", true)]
    [InlineData("Orders_DB", true)]
    [InlineData("2checkout", false)]
    [InlineData("orders db", false)]
    [InlineData("checkout!", false)]
    [InlineData("",false)]
    [InlineData(null,false)]
    public void IsValid_ReturnsExpectedResult(string? id, bool expected)
    {
        // Act
        bool result = LoadWithResourceId(id).Status == MapLoadStatus.Success;
        // Assert
        Assert.Equal(expected, result);
    }

    [Fact]
    public void IsValid_Accepts64Characters()
    {
        // Arrange
        string id = new string('a', 64);
        // Act
        bool actual = LoadWithResourceId(id).Status == MapLoadStatus.Success;
        // Assert
        Assert.True(actual);
    }

    [Fact]
    public void IsValid_Rejects65Characters()
    {
        // Arrange
        string id = new string('a', 65);
        
        Assert.Equal(MapIssueCode.InvalidIdentifier, LoadWithResourceId(id).Issue?.Code);
    }

    private static MapLoadResult LoadWithResourceId(string? id) =>
        DependencyMapReader.Load(JsonSerializer.SerializeToUtf8Bytes(new
        {
            schemaVersion = 1,
            datasetId = "test",
            resources = new[] { new { id, name = "Orders", kind = "service", owner = "commerce" } },
            dependencies = Array.Empty<object>()
        }));
}
