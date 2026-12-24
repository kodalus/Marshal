using FluentAssertions;
using Marshal.UI.ViewModels;
using Xunit;

namespace Marshal.Tests;

/// <summary>
/// Godzina zakończenia pokazywana w karcie zadania — pora doby, nie chwila.
/// </summary>
/// <remarks>
/// W modelu nie ma godziny końca: jest początek i długość. Karta pokazuje końcówkę
/// wyliczoną z tych dwóch, a przy pracy przez północ wychodzi z tego 25:00 — wartość,
/// która jako pora doby nie istnieje. Na Androidzie taka wartość wywracała kartę przy
/// dotknięciu pola, bo tarcza systemu żąda pory doby. Stąd zawijanie i stąd te testy:
/// liczy je zwykła arytmetyka, którą łatwo popsuć w sposób niewidoczny na oko.
/// </remarks>
public sealed class EndTimeTests
{
    private static readonly TimeSpan Start = new(22, 30, 0);

    [Fact]
    public void Praca_przez_polnoc_konczy_sie_o_pierwszej_a_nie_o_dwudziestej_piatej()
    {
        // Wczoraj od 22:30 przez sto pięćdziesiąt minut. Bez zawinięcia pole dostawało
        // 25:00 — pokazywane jako „01:00", bo zapis godzin gubi dobę po cichu.
        TaskDetailViewModel.WithinDay(Start + TimeSpan.FromMinutes(150))
            .Should().Be(new TimeSpan(1, 0, 0));
    }

    [Fact]
    public void Zadanie_w_srodku_dnia_zostaje_bez_zmiany()
    {
        TaskDetailViewModel.WithinDay(new TimeSpan(14, 0, 0) + TimeSpan.FromMinutes(30))
            .Should().Be(new TimeSpan(14, 30, 0));
    }

    [Fact]
    public void Koniec_dokladnie_o_polnocy_to_zero_a_nie_doba()
    {
        // Zadanie od 23:30 na pół godziny kończy się o 24:00. Jako pora doby to 00:00.
        TaskDetailViewModel.WithinDay(new TimeSpan(23, 30, 0) + TimeSpan.FromMinutes(30))
            .Should().Be(TimeSpan.Zero);
    }

    [Fact]
    public void Ostatnia_minuta_doby_zostaje_ostatnia_minuta()
    {
        TaskDetailViewModel.WithinDay(new TimeSpan(23, 59, 0))
            .Should().Be(new TimeSpan(23, 59, 0));
    }

    [Fact]
    public void Dluzsze_niz_doba_schodzi_do_pory_doby()
    {
        // Przypadek, którego w zadaniach nie ma, ale arytmetyka ma na niego odpowiedź:
        // trzydzieści godzin od 22:30 to 04:30 — drugiego dnia, czego pole nie pokaże.
        // Prawdą zostaje długość w bazie; pole godziny jest jej stratnym widokiem.
        TaskDetailViewModel.WithinDay(Start + TimeSpan.FromHours(30))
            .Should().Be(new TimeSpan(4, 30, 0));
    }

    [Fact]
    public void Obieg_sie_zamyka_wpisana_dlugosc_wraca_ta_sama()
    {
        // Druga połowa zasady siedzi w karcie: gdy koniec nie jest późniejszy od
        // początku, długość liczy się przez dobę. Tu stoi ta sama arytmetyka, żeby
        // widać było, że jedno odwraca drugie — sto pięćdziesiąt minut wraca jako
        // sto pięćdziesiąt, a nie jako dziewięćdziesiąt.
        var shown = TaskDetailViewModel.WithinDay(Start + TimeSpan.FromMinutes(150));

        var length = shown > Start ? shown - Start : shown + TimeSpan.FromDays(1) - Start;

        length.TotalMinutes.Should().Be(150);
    }
}
