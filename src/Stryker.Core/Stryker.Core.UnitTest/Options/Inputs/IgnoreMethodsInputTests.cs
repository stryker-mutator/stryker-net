using System.Linq;
using Shouldly;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Stryker.Configuration.Options.Inputs;

namespace Stryker.Core.UnitTest.Options.Inputs;

[TestClass]
public class IgnoreMethodsInputTests : TestBase
{
    [TestMethod]
    public void ShouldHaveHelpText()
    {
        var target = new IgnoreMethodsInput();
        target.HelpText.ShouldBe(@"Ignore mutations on method parameters. End a pattern with [n] to ignore only argument n (zero-based) of the call. | default: []");
    }

    [TestMethod]
    public void ShouldReturnRegex()
    {
        var target = new IgnoreMethodsInput { SuppliedInput = new[] { "Dispose" } };

        var result = target.Validate();

        result.ShouldHaveSingleItem().ToString().ShouldBe(@"^(?:[^.]*\.)*Dispose(<[^>]*>)?$");
    }

    [TestMethod]
    public void ShouldReturnMultipleItems()
    {
        var target = new IgnoreMethodsInput { SuppliedInput = new[] { "Dispose", "Test" } };

        var result = target.Validate();

        result.Count().ShouldBe(2);
        result.First().ToString().ShouldBe(@"^(?:[^.]*\.)*Dispose(<[^>]*>)?$");
        result.Last().ToString().ShouldBe(@"^(?:[^.]*\.)*Test(<[^>]*>)?$");
    }

    [TestMethod]
    public void ShouldSplitArgumentPatternsFromMethodPatterns()
    {
        var target = new IgnoreMethodsInput { SuppliedInput = new[] { "Dispose", "*FeatureFlagProvider.Get*[1]" } };

        target.Validate().ShouldHaveSingleItem().ToString().ShouldBe(@"^(?:[^.]*\.)*Dispose(<[^>]*>)?$");
        var argument = target.ValidateArguments().ShouldHaveSingleItem();
        argument.Index.ShouldBe(1);
        argument.Method.ToString().ShouldBe(@"^(?:[^.]*\.)*[^.]*FeatureFlagProvider\.Get[^.]*(<[^>]*>)?$");
    }

    [TestMethod]
    public void ShouldHaveDefault()
    {
        var target = new IgnoreMethodsInput { SuppliedInput = null };

        var result = target.Validate();

        result.ShouldBeEmpty();
    }
}
