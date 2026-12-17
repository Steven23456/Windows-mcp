using System.Reflection;
using FluentAssertions;
using Moq;
using WindowsMcp.Abstractions;
using WindowsMcp.Services;
using WindowsMcp.Tools;
using Xunit;

namespace WindowsMcp.Tests.Services;

/// <summary>
/// Review F7 (P4 round 2): the refusals an acting tool now makes BEFORE it waits for the desktop
/// are pulled out as validators. A validator that touched UI Automation or a service would put a
/// live call back in front of the lease, so each is pinned two ways: structurally (static, values
/// in, nothing injected - it has nothing to call), and by behaviour (what it refuses and accepts).
/// The wired-up order is <c>DesktopCoordinatorTests.An_argument_refusal_comes_back_at_once_while_another_call_holds_the_desktop</c>.
/// </summary>
[Trait("Category", "Unit")]
public sealed class PreLeaseValidatorTests
{
    private const BindingFlags AnyStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    public static TheoryData<Type, string> Validators => new()
    {
        { typeof(Observation), "Validate" },
        { typeof(UIAutomationService), "CheckInteract" },
        { typeof(PowerService), "CheckAction" },
        { typeof(InputTools), "CheckTarget" },
        // review N4 (round 3): the value checks SequenceSteps.Parse shares with the tools
        { typeof(InputTools), "CheckClick" },
        { typeof(InputTools), "CheckType" },
        { typeof(InputTools), "CheckKey" },
        { typeof(InputTools), "CheckScroll" },
        { typeof(InputTools), "CheckDrag" },
    };

    [Theory]
    [MemberData(nameof(Validators))]
    public void A_pre_lease_validator_is_static_and_takes_only_values(Type owner, string name)
    {
        var methods = owner.GetMethods(AnyStatic).Where(m => m.Name == name).ToArray();
        methods.Should().NotBeEmpty("{0}.{1} is a static validator", owner.Name, name);
        owner.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).Should()
            .NotContain(m => m.Name == name, "an instance validator could reach the service's UI Automation or native seams");

        foreach (var m in methods)
            m.GetParameters().Select(p => Nullable.GetUnderlyingType(p.ParameterType) ?? p.ParameterType)
                .Should().OnlyContain(t => t == typeof(string) || t == typeof(int) || t == typeof(bool),
                    "{0}.{1} sees only the call's own arguments, so it cannot call UI Automation or a service", owner.Name, name);
    }

    // ---- PowerService.CheckAction ----------------------------------------------------------------

    [Theory]
    [InlineData("shutdown")]
    [InlineData("REBOOT")]
    [InlineData("logoff")]
    [InlineData("Lock")]
    [InlineData("sleep")]
    [InlineData("hibernate")]
    public void CheckAction_accepts_every_power_action_in_any_case(string action)
        => FluentActions.Invoking(() => PowerService.CheckAction(action)).Should().NotThrow();

    [Theory]
    [InlineData("explode")]
    [InlineData("")]
    [InlineData(" shutdown")]
    [InlineData(null)]
    public void CheckAction_refuses_anything_else_naming_the_choices(string? action)
        => FluentActions.Invoking(() => PowerService.CheckAction(action!)).Should().Throw<ArgumentException>()
            .WithMessage("*shutdown|reboot|logoff|lock|sleep|hibernate*");

    // ---- UIAutomationService.CheckInteract ---------------------------------------------------------

    [Theory]
    [InlineData("INVOKE", null, "invoke")]
    [InlineData("type", "", "type")]
    [InlineData("set_value", "42", "set_value")]
    [InlineData("expand", "", "expand")]
    [InlineData("scroll_into_view", null, "scroll_into_view")]
    [InlineData("select", null, "select")]
    public void CheckInteract_returns_the_lower_cased_verb(string action, string? value, string verb)
        => UIAutomationService.CheckInteract(action, value).Should().Be(verb);

    [Theory]
    [InlineData("explode", null, "action")]
    [InlineData("type", null, "value")]
    [InlineData("set_value", null, "value")]
    [InlineData("expand", "x", "value")]
    [InlineData("collapse", "x", "value")]
    [InlineData("scroll_into_view", "x", "value")]
    public void CheckInteract_refuses_a_bad_call_naming_the_argument(string action, string? value, string param)
        => FluentActions.Invoking(() => UIAutomationService.CheckInteract(action, value)).Should().Throw<ArgumentException>()
            .Which.ParamName.Should().Be(param);

    // ---- Observation.Validate ---------------------------------------------------------------------

    [Theory]
    [InlineData("none", 0, null)]
    [InlineData("FOREGROUND", 5000, null)]
    [InlineData("window", 250, "el_3")]
    public void Validate_accepts_a_good_observe_and_settle(string observe, int settle, string? elementId)
        => FluentActions.Invoking(() => Observation.Validate(observe, settle, elementId)).Should().NotThrow();

    [Theory]
    [InlineData("bogus", 0, null, "observe")]
    [InlineData("none", -1, null, "settle_ms")]
    [InlineData("none", 5001, null, "settle_ms")]
    [InlineData("window", 0, null, "observe")]
    [InlineData("window", 0, " ", "observe")]
    public void Validate_refuses_naming_the_argument(string observe, int settle, string? elementId, string param)
        => FluentActions.Invoking(() => Observation.Validate(observe, settle, elementId)).Should().Throw<ArgumentException>()
            .Which.ParamName.Should().Be(param);
    // ---- review N5 (round 3): Validate and the observation itself refuse alike ------------------------

    public static TheoryData<string?, int, string?> ObservePairs()
    {
        var data = new TheoryData<string?, int, string?>();
        foreach (var observe in new string?[] { "none", "NONE", "foreground", "window", "Window", "bogus", "", null })
            foreach (var settle in new[] { -1, 0, 5000, 5001 })
                foreach (var element in new string?[] { null, " ", "el_1" })
                    data.Add(observe, settle, element);
        return data;
    }

    [Theory]
    [MemberData(nameof(ObservePairs))]
    public async Task Validate_and_the_observation_give_the_same_refusal(string? observe, int settle, string? elementId)
    {
        // One source of truth: the pre-lease Validate and AroundAsync's own preparation must refuse the
        // same pairs with the same type, message and ParamName, and pass the same pairs.
        Exception? byValidate = null;
        try { Observation.Validate(observe!, settle, elementId); }
        catch (Exception ex) { byValidate = ex; }

        var uia = new Mock<IUIAutomationService>();
        var observation = new Observation(uia.Object) { Delay = (_, _) => Task.CompletedTask };
        bool acted = false;
        Exception? byObservation = null;
        try
        {
            await observation.AroundAsync(observe!, settle, elementId, CancellationToken.None, () => { acted = true; return Task.FromResult("done"); });
        }
        catch (Exception ex) { byObservation = ex; }

        if (byValidate is null)
        {
            acted.Should().BeTrue("Validate passes ({0}, {1}, {2}), so the observation must not refuse before acting: {3}",
                observe, settle, elementId, byObservation?.Message);
            return;
        }
        acted.Should().BeFalse("a refused call never acts");
        byObservation.Should().NotBeNull("Validate refuses ({0}, {1}, {2}): {3}", observe, settle, elementId, byValidate.Message);
        byObservation!.GetType().Should().Be(byValidate.GetType());
        byObservation.Message.Should().Be(byValidate.Message);
        ((ArgumentException)byObservation).ParamName.Should().Be(((ArgumentException)byValidate).ParamName);
    }
}
