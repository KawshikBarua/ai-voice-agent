using AiReceptionist.SecurityTests;

await AppointmentTests.RunAsync();
await SlotSuggestionTests.RunAsync();
await NetworkTests.RunAsync();
SeedAndViewTests.Run();
HardeningTests.Run();
await VoiceIdentityTests.RunAsync();
await SessionTests.RunAsync();
await SessionDatabaseTests.RunAsync();
ConsoleSessionTests.Run();
await HousekeepingTests.RunAsync();

Console.WriteLine(Check.Failures == 0 ? "All security checks passed." : $"{Check.Failures} check(s) failed.");
return Check.Failures == 0 ? 0 : 1;
