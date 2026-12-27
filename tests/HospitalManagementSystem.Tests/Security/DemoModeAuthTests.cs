using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using HospitalManagementSystem.Controllers;
using HospitalManagementSystem.Models;
using HospitalManagementSystem.Tests.Fixtures;
using Xunit;

namespace HospitalManagementSystem.Tests.Security
{
    public class DemoModeAuthTests
    {
        private sealed class FakeWebHostEnvironment : IWebHostEnvironment
        {
            public string EnvironmentName { get; set; } = "Production";
            public string ApplicationName { get; set; } = "HospitalManagementSystem";
            public string WebRootPath { get; set; } = string.Empty;
            public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
            public string ContentRootPath { get; set; } = string.Empty;
            public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        }

        private sealed class FakeAuthenticationService : IAuthenticationService
        {
            public ClaimsPrincipal? SignedInPrincipal { get; private set; }

            public Task<AuthenticateResult> AuthenticateAsync(HttpContext context, string? scheme)
                => Task.FromResult(AuthenticateResult.NoResult());

            public Task ChallengeAsync(HttpContext context, string? scheme, AuthenticationProperties? properties)
                => Task.CompletedTask;

            public Task ForbidAsync(HttpContext context, string? scheme, AuthenticationProperties? properties)
                => Task.CompletedTask;

            public Task SignInAsync(HttpContext context, string? scheme, ClaimsPrincipal principal, AuthenticationProperties? properties)
            {
                SignedInPrincipal = principal;
                return Task.CompletedTask;
            }

            public Task SignOutAsync(HttpContext context, string? scheme, AuthenticationProperties? properties)
                => Task.CompletedTask;
        }

        private static (AuthController Controller, FakeAuthenticationService AuthService) CreateController(
            Models.ApplicationDbContext context,
            string environmentName,
            bool demoModeEnabled)
        {
            var env = new FakeWebHostEnvironment { EnvironmentName = environmentName };
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["DemoMode:Enabled"] = demoModeEnabled.ToString()
                })
                .Build();

            var authService = new FakeAuthenticationService();
            var services = new ServiceCollection();
            services.AddSingleton<IAuthenticationService>(authService);
            services.AddSingleton<IUrlHelperFactory, UrlHelperFactory>();

            var controller = new AuthController(context, env, configuration: config)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext
                    {
                        RequestServices = services.BuildServiceProvider()
                    },
                    RouteData = new Microsoft.AspNetCore.Routing.RouteData(),
                    ActionDescriptor = new Microsoft.AspNetCore.Mvc.Controllers.ControllerActionDescriptor()
                }
            };

            return (controller, authService);
        }

        private static async Task EnsureMockUsersAsync(ApplicationDbContext context)
        {
            if (!await context.Users.AnyAsync(u => u.Username == "admin"))
            {
                var adminRole = await context.Roles.FirstAsync(r => r.RoleName == "Admin");
                context.Users.Add(new User
                {
                    Username = "admin",
                    FullName = "System Admin",
                    RoleId = adminRole.Id,
                    Category = "Management",
                    PasswordHash = "test-hash",
                    SecurityStamp = Guid.NewGuid().ToString("N"),
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                });
            }

            if (!await context.Users.AnyAsync(u => u.Username == "drmock"))
            {
                var doctorRole = await context.Roles.FirstAsync(r => r.RoleName == "Doctor");
                context.Users.Add(new User
                {
                    Username = "drmock",
                    FullName = "Dr. Mock",
                    RoleId = doctorRole.Id,
                    Category = "Consultant",
                    PasswordHash = "test-hash",
                    SecurityStamp = Guid.NewGuid().ToString("N"),
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                });
            }

            await context.SaveChangesAsync();
        }

        [Fact]
        public async Task MockLogin_InProduction_WithDemoModeDisabled_ReturnsNotFound()
        {
            await using var context = await TestDbContextFactory.CreateSeededDbContextAsync();
            await EnsureMockUsersAsync(context);
            var (controller, authService) = CreateController(context, "Production", demoModeEnabled: false);

            var result = await controller.MockLogin("Admin");

            Assert.IsType<NotFoundResult>(result);
            Assert.Null(authService.SignedInPrincipal);
        }

        [Fact]
        public async Task MockLogin_InProduction_WithDemoModeEnabled_SignsInAndRedirects()
        {
            await using var context = await TestDbContextFactory.CreateSeededDbContextAsync();
            await EnsureMockUsersAsync(context);
            var (controller, authService) = CreateController(context, "Production", demoModeEnabled: true);

            var result = await controller.MockLogin("Admin");

            var redirect = Assert.IsType<RedirectToActionResult>(result);
            Assert.Equal("Index", redirect.ActionName);
            Assert.Equal("Home", redirect.ControllerName);
            Assert.NotNull(authService.SignedInPrincipal);
            Assert.Equal("Admin", authService.SignedInPrincipal!.FindFirstValue(ClaimTypes.Role));
        }

        [Fact]
        public async Task MockLogin_InDevelopment_WithDemoModeDisabled_SignsInAndRedirects()
        {
            await using var context = await TestDbContextFactory.CreateSeededDbContextAsync();
            await EnsureMockUsersAsync(context);
            var (controller, authService) = CreateController(context, "Development", demoModeEnabled: false);

            var result = await controller.MockLogin("Doctor");

            var redirect = Assert.IsType<RedirectToActionResult>(result);
            Assert.Equal("Index", redirect.ActionName);
            Assert.Equal("DoctorDashboard", redirect.ControllerName);
            Assert.NotNull(authService.SignedInPrincipal);
            Assert.Equal("Doctor", authService.SignedInPrincipal!.FindFirstValue(ClaimTypes.Role));
        }
    }
}
