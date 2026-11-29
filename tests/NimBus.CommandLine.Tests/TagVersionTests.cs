#pragma warning disable CA1707, CA2007
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace NimBus.CommandLine.Tests;

/// <summary>
/// Deploy-time version stamping: release tags normalize to MSBuild Version
/// values so the WebApp footer / platformVersion reports the tag instead of
/// the 0.0.0 placeholder.
/// </summary>
[TestClass]
public class TagVersionTests
{
    [TestMethod]
    [DataRow("v1.2.0", "1.2.0")]
    [DataRow("V1.2.0", "1.2.0")]
    [DataRow("1.2.0", "1.2.0")]
    [DataRow(" v1.2.0 \n", "1.2.0")]
    [DataRow("v1.2.0-rc.1", "1.2.0-rc.1")]
    [DataRow("v10.20.30.40", "10.20.30.40")]
    public void Valid_tags_normalize(string tag, string expected)
    {
        Assert.IsTrue(SourceBuildArtifactSource.TryNormalizeTagVersion(tag, out var version));
        Assert.AreEqual(expected, version);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("   ")]
    [DataRow("latest")]
    [DataRow("v1")]
    [DataRow("release-2026-07")]
    [DataRow("v1.x")]
    public void Invalid_tags_are_rejected(string? tag)
    {
        Assert.IsFalse(SourceBuildArtifactSource.TryNormalizeTagVersion(tag, out _));
    }
}
