using System;
using JunimoServer.Util;
using Xunit;

namespace JunimoServer.UnitTests;

public class GameStoreSettingTests
{
    [Theory]
    [InlineData(null, GameStore.Steam)]
    [InlineData("", GameStore.Steam)]
    [InlineData("steam", GameStore.Steam)]
    [InlineData("gog", GameStore.Gog)]
    [InlineData(" GOG ", GameStore.Gog)]
    public void ParsesTheStore(string? value, GameStore expected)
    {
        Assert.Equal(expected, GameStoreSetting.Parse(value));
    }

    [Fact]
    public void RejectsAnUnknownStore()
    {
        Assert.Throws<ArgumentException>(() => GameStoreSetting.Parse("epic"));
    }

    [Theory]
    [InlineData(null, GameStore.Steam)]
    [InlineData("steam", GameStore.Steam)]
    [InlineData("gog", GameStore.Gog)]
    [InlineData("GOG", GameStore.Gog)]
    public void AcceptsTheStoreItWasBuiltFor(string? value, GameStore built)
    {
        Assert.Null(GameStoreSetting.DescribeMismatch(value, built));
    }

    [Theory]
    [InlineData("gog", GameStore.Steam)]
    [InlineData("steam", GameStore.Gog)]
    [InlineData(null, GameStore.Gog)]
    [InlineData("epic", GameStore.Gog)]
    public void RejectsAnotherStore(string? value, GameStore built)
    {
        Assert.Contains(GameStoreSetting.EnvVar, GameStoreSetting.DescribeMismatch(value, built));
    }
}
