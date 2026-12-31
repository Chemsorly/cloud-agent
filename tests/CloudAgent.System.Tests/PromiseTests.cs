using CloudAgent.Contracts;
using CloudAgent.TestHost;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace CloudAgent.System.Tests;

/// <summary>What the project is for: start a task, turn the device off, go on from another one.</summary>
public sealed class PromiseTests(Complete fixture) : IClassFixture<Complete>
{
    private readonly Installation _system = fixture.System;

    [Fact]
    public async Task From_the_evening_to_the_morning()
    {
        var browsers = await Shared.Browsers;
        var user = $"user-{Guid.NewGuid():N}";

        var evening = await browsers.OpenAsync(_system.Address, user);
        await evening.GetByLabel("Task").FillAsync("count 50 100");
        await evening.GetByRole(AriaRole.Button, new() { Name = "Start" }).ClickAsync();
        await Expect(evening.Locator(".say")).ToContainTextAsync("0 1 2 3 ");
        await evening.Context.CloseAsync();

        foreach (var replica in _system.Replicas.ToArray())
            await _system.ReplaceAsync(replica);

        var morning = await browsers.OpenAsync(_system.Address, user, "webkit", phone: true);
        await morning.GetByRole(AriaRole.Listitem).GetByRole(AriaRole.Link).ClickAsync();
        await Expect(morning.GetByRole(AriaRole.Status)).ToHaveTextAsync("Awake");
        await Expect(morning.Locator(".me")).ToHaveTextAsync(["count 50 100"]);
        await Expect(morning.Locator(".say")).ToHaveTextAsync([Steps.Numbers(50).Trim()]);

        await morning.GetByLabel("Message").FillAsync("model");
        await morning.GetByRole(AriaRole.Button, new() { Name = "Send" }).ClickAsync();
        await Expect(morning.Locator(".me")).ToHaveTextAsync(["count 50 100", "model"]);
        await Expect(morning.Locator(".say")).ToHaveTextAsync([Steps.Numbers(50).Trim(), "small low"]);
    }
}
