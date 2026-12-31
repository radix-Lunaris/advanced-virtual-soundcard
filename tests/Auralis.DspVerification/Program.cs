int passed = 0, failed = 0;
void Test(string name, Action body)
{
    try { body(); Console.WriteLine($"PASS {name}"); passed++; }
    catch (Exception error) { Console.Error.WriteLine($"FAIL {name}: {error}"); failed++; }
}
ChannelTests.Run(Test);
EffectsTests.Run(Test);
MixerIntegrationTests.Run(Test);
AdvancedTests.Run(Test);
LimiterTests.Run(Test);
ModulationTests.Run(Test);
ConfigurationUpdateTests.Run(Test);
Console.WriteLine($"{passed} passed; {failed} failed");
return failed == 0 ? 0 : 1;
