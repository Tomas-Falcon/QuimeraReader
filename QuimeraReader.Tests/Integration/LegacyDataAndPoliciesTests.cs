using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using QuimeraReader.API.Security;
using QuimeraReader.Domain.Entities;
using QuimeraReader.Infrastructure.Identity;

namespace QuimeraReader.Tests.Integration;

public class LegacyDataAndPoliciesTests
{
    [Fact]
    public async Task FirstAdmin_ClaimsThePreviousReadingData_AndClaimingAgainChangesNothing()
    {
        using var factory = new QuimeraApiFactory();
        int readId = 0, untouchedId = 0;
        await factory.WithDbAsync(async db =>
        {
            var read = new Book { Title = "Leído antes de los usuarios", EpubFilePath = "/library/a.epub", ReadingStatus = "Read", LastReadAt = new DateTime(2026, 10, 1), PercentageCompleted = 1, IsReadInHardcover = true };
            var untouched = new Book { Title = "Nunca abierto", EpubFilePath = "/library/b.epub" };
            db.Books.AddRange(read, untouched);
            await db.SaveChangesAsync();
            db.BookAnnotations.Add(new BookAnnotation { BookId = read.Id, CfiRange = "epubcfi(/6/2)", SelectedText = "nota vieja" });
            await db.SaveChangesAsync();
            readId = read.Id;
            untouchedId = untouched.Id;
        });

        var admin = await factory.AdminClientAsync();

        var view = await admin.GetFromJsonAsync<JsonElement>($"api/books/{readId}");
        view.GetProperty("readingStatus").GetString().Should().Be("Read");
        view.GetProperty("percentageCompleted").GetDouble().Should().Be(1);
        (await admin.GetFromJsonAsync<JsonElement>($"api/books/{readId}/annotations")).GetArrayLength().Should().Be(1);

        await factory.WithDbAsync(async db =>
        {
            var adminId = (await LegacyDataClaimer.FirstAdminIdAsync(db))!.Value;
            var states = await db.UserBookStates.CountAsync();
            states.Should().Be(1, "solo los libros con algo del usuario tienen fila");
            (await db.UserBookStates.AnyAsync(s => s.BookId == untouchedId)).Should().BeFalse();

            var again = await LegacyDataClaimer.ClaimAsync(db, adminId);
            again.StatesCreated.Should().Be(0);
            again.AnnotationsClaimed.Should().Be(0);
            (await db.UserBookStates.CountAsync()).Should().Be(1);
            (await db.BookAnnotations.CountAsync(a => a.UserId == adminId)).Should().Be(1);
        });
    }

    [Fact]
    public async Task Setup_RequiresTheOneTimeCode_AndOnlyWorksOnce()
    {
        using var factory = new QuimeraApiFactory();
        var client = factory.NewClient();

        var status = await client.GetFromJsonAsync<JsonElement>("api/auth/status");
        status.GetProperty("setupRequired").GetBoolean().Should().BeTrue();

        var wrong = await client.PostAsJsonAsync("api/auth/setup", new { Code = "AAAA-BBBB-CCCC", UserName = "intruso", Password = "intruso-password" });
        wrong.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        await factory.AdminClientAsync();
        var replay = await client.PostAsJsonAsync("api/auth/setup", new { Code = "x", UserName = "otro", Password = "otro-password-1" });
        replay.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await client.GetFromJsonAsync<JsonElement>("api/auth/status")).GetProperty("setupRequired").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public void EveryControllerAction_DeclaresItsAuthorization()
    {
        var controllers = typeof(Program).Assembly.GetTypes()
            .Where(t => typeof(ControllerBase).IsAssignableFrom(t) && !t.IsAbstract);
        var missing = new List<string>();

        foreach (var controller in controllers)
        {
            var classAnonymous = controller.GetCustomAttribute<AllowAnonymousAttribute>() != null;
            var classPolicy = controller.GetCustomAttributes<AuthorizeAttribute>().Any(a => !string.IsNullOrEmpty(a.Policy));
            var actions = controller.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
                .Where(m => !m.IsSpecialName && m.GetCustomAttribute<NonActionAttribute>() == null);

            foreach (var action in actions)
            {
                var explicitAction = action.GetCustomAttribute<AllowAnonymousAttribute>() != null
                                     || action.GetCustomAttributes<AuthorizeAttribute>().Any(a => !string.IsNullOrEmpty(a.Policy));
                if (!explicitAction && !classAnonymous && !classPolicy) missing.Add($"{controller.Name}.{action.Name}");

                foreach (var authorize in action.GetCustomAttributes<AuthorizeAttribute>())
                {
                    new[] { Policies.Session, Policies.Reader, Policies.Admin }.Should().Contain(authorize.Policy, $"{controller.Name}.{action.Name} usa una política conocida");
                }
            }
        }

        missing.Should().BeEmpty("toda acción debe declarar [Authorize(Policy = ...)] o [AllowAnonymous]");
    }

    [Fact]
    public void AnonymousActions_AreOnlyTheAuthEntryPoints()
    {
        var anonymous = typeof(Program).Assembly.GetTypes()
            .Where(t => typeof(ControllerBase).IsAssignableFrom(t))
            .SelectMany(t => t.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly).Select(m => (t, m)))
            .Where(x => x.m.GetCustomAttribute<AllowAnonymousAttribute>() != null)
            .Select(x => $"{x.t.Name}.{x.m.Name}")
            .ToList();

        anonymous.Should().BeEquivalentTo(new[] { "AuthController.GetStatus", "AuthController.Login", "AuthController.Setup", "AuthController.Logout" });
    }
}
