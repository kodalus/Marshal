using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Marshal.Application.Abstractions;
using Marshal.Application.Calendar;
using Marshal.Application.Repositories;
using Marshal.Application.UseCases;
using Marshal.Domain.Recurrence;
using Marshal.Domain.Series;
using Marshal.Domain.Diagnostics;
using Marshal.Domain.Tasks;

namespace Marshal.UI.ViewModels;

/// <summary>
/// Szczegół zadania: termin, dzień wykonania, przypomnienie i rytm (etap 4).
/// </summary>
/// <remarks>
/// Jedno wejście do wszystkiego, co etap 4 dołożył do modelu. Osobny ekran na każdą
/// z tych rzeczy oznaczałby cztery miejsca do znalezienia zamiast jednego, a wszystkie
/// cztery dotyczą tej samej decyzji: kiedy to ma się zdarzyć.
/// </remarks>
public sealed partial class TaskDetailViewModel(
    TaskEditService edit, IClock clock, IAreaRepository areas, IProjectRepository projects,
    InboxService inbox, IActivityLog log,

    // Nieobowiązkowa: karta zadania działa bez niej i wtedy po prostu nie ma pod dniem
    // drugiej daty.
    LunarLabels? lunar = null)
    : ObservableObject
{
    private Guid _id;
    private bool _loading;

    /// <summary>
    /// Czy otwarte zadanie niesie rytm — czyli czy jest wystąpieniem serii.
    /// </summary>
    /// <remarks>
    /// Ze <b>stanu zapisanego</b>, nie z pól formularza. Rytm dopiero wybrany w oknie
    /// i jeszcze niezapisany nie czyni z zadania wystąpienia serii, bo serii jeszcze
    /// nie ma — a pytanie „co zrobić z resztą" miałoby wtedy puste odniesienie.
    /// </remarks>
    private bool _openedRhythm;

    /// <summary>Seria otwarta do edycji — wtedy okno mówi o całej serii, nie o dniu.</summary>
    private Guid _series;

    /// <summary>
    /// Odbicie tego zadania w Google, gdy je ma.
    /// </summary>
    /// <remarks>
    /// Zadanie z godziną dostaje w Google swoje wydarzenie i to jest to samo wydarzenie,
    /// któremu da się dopisać gościa — tylko otwiera się nakładką szczegółu, a nie kartą
    /// wydarzenia. Trzymane tutaj, żeby okno miało co podstawić kalendarzowi; sama
    /// nakładka nie zna drogi do Google i nie ma jej poznawać.
    /// </remarks>
    public Guid? SharedCalendarId { get; private set; }

    public string? SharedEventId { get; private set; }

    /// <summary>
    /// Kalendarz — wyłącznie po to, żeby karta zadania miała skąd wziąć listę osób
    /// i drogę do Google.
    /// </summary>
    /// <remarks>
    /// Jeden model widoku sięgający po drugi jest kosztem i jest świadomy. Lista osób
    /// i zapraszanie należą do kalendarza i mają tam zostać: przepisanie ich tutaj dałoby
    /// dwie listy tych samych osób i dwie drogi do Google, a te rozjeżdżają się przy
    /// pierwszej zmianie w jednej z nich. Podstawiane przez okno, które i tak trzyma oba.
    /// </remarks>
    public CalendarViewModel? Calendar { get; set; }

    /// <summary>
    /// Czy okno jest wąskie — czyli czy patrzymy na to przez telefon.
    /// </summary>
    /// <remarks>
    /// Rozstrzyga o podpisach pól odsłanianych przyciskami u góry karty. Na pulpicie
    /// przycisk ma dymek i wystarcza za podpis; na dotyku dymka nie ma czym wywołać,
    /// więc podpis zostaje jedyną drogą, którą da się przejść raz i zapamiętać.
    /// Podstawiane przez okno, bo szerokość zna okno, a nie karta.
    /// </remarks>
    [ObservableProperty]
    public partial bool IsNarrow { get; set; }

    /// <summary>Czy to zadanie da się komuś pokazać — czyli czy jest już w Google.</summary>
    /// <remarks>
    /// Przycisk, który kończy się odmową, jest gorszy od jego braku — ale <b>milczenie
    /// jest gorsze od obu</b>. Zadanie z dniem trafia do Google samo i wtedy da się je
    /// pokazać; zanim tam trafi, nie ma czego pokazywać. Te dwie chwile wyglądały
    /// z ekranu identycznie: sekcji nie było i nic nie mówiło, dlaczego.
    /// </remarks>
    public bool CanShowToPerson => SharedCalendarId is not null && SharedEventId is { Length: > 0 };

    /// <summary>
    /// Czy w ogóle mówić o pokazywaniu osobie przy tym zadaniu.
    /// </summary>
    /// <remarks>
    /// Zadanie z dniem ma swoje odbicie w Google — albo będzie je miało za chwilę,
    /// bo wysyłka idzie po zapisie. Zadanie bez dnia nie ma i mieć nie będzie:
    /// kalendarz nie umie pokazać „kiedyś w tym tygodniu", więc sekcja przy nim
    /// byłaby obietnicą bez pokrycia.
    /// </remarks>
    public bool MentionShowToPerson => IsExisting && (DoDate is not null || Deadline is not null);

    /// <summary>Czemu pokazać się jeszcze nie da. Puste, gdy da się.</summary>
    public string? ShowToPersonProblem => CanShowToPerson
        ? null
        : "To zadanie nie ma jeszcze swojego wydarzenia w Google. Trafia tam po zapisie — "
            + "jeśli nie trafia, w Ustawieniach nie jest wskazany kalendarz główny, "
            + "a w dzienniku stoi wtedy wpis o pominiętej wysyłce.";

    /// <summary>Ile trwa zadanie z godziną, ale bez podanego końca (spec 11).</summary>
    private const int DefaultMinutes = 30;

    [ObservableProperty]
    public partial bool IsOpen { get; set; }

    [ObservableProperty]
    public partial string Title { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Note { get; set; } = string.Empty;

    [ObservableProperty]
    public partial DateTimeOffset? DoDate { get; set; }

    /// <summary>
    /// Dzień wykonania po księżycowemu — pod polem daty, nie zamiast niego.
    /// </summary>
    /// <remarks>
    /// Tu jest miejsce na pełny podpis, bo karta ma szerokość okna, a nie jedną siódmą
    /// ekranu jak kolumna siatki. Dlatego właśnie tutaj stoi nazwa miesiąca i jego
    /// długość — czyli to, czego w nagłówku kolumny nie da się zmieścić.
    /// </remarks>
    public string? LunarWhen => ToDate(DoDate) is { } day ? lunar?.Full(day) : null;

    public bool HasLunarWhen => LunarWhen is not null;

    partial void OnDoDateChanged(DateTimeOffset? value)
    {
        OnPropertyChanged(nameof(LunarWhen));
        OnPropertyChanged(nameof(HasLunarWhen));
    }

    /// <summary>
    /// Godzina rozpoczęcia i zakończenia.
    /// </summary>
    /// <remarks>
    /// Koniec nie jest osobnym polem w modelu: zadanie ma oszacowanie długości i to
    /// ono rysuje blok na siatce. Koniec jest więc innym sposobem powiedzenia tego
    /// samego — wpisanie go przelicza się na minuty, a brak zostawia trzydzieści.
    /// Dwie prawdy o jednej rzeczy rozjechałyby się przy pierwszej zmianie jednej z nich.
    /// </remarks>
    [ObservableProperty]
    public partial TimeSpan? DoTime { get; set; }

    [ObservableProperty]
    public partial TimeSpan? EndTime { get; set; }

    /// <summary>
    /// Miejsce zadania: obszar albo projekt w nim. Puste znaczy „jeszcze
    /// nierozstrzygnięte” — tak wygląda wrzut.
    /// </summary>
    /// <remarks>
    /// Do dziś było tu samo pole obszaru, a projekt dało się ustawić wyłącznie z menu
    /// podręcznego na liście — czyli szczegół zadania pokazywał **część** jego
    /// przynależności i nie dawało się jej stąd poprawić. Jedno drzewko zamiast dwóch
    /// pól zamyka też stan sprzeczny: projekt z jednego obszaru przy wybranym drugim.
    /// </remarks>
    [ObservableProperty]
    public partial PlacementChoice? SelectedPlacement { get; set; }

    public ObservableCollection<PlacementChoice> Placements { get; } = [];

    /// <summary>
    /// Czy pokazywać resztę pól.
    /// </summary>
    /// <remarks>
    /// Okno miało dwanaście pól jedno pod drugim i trzeba było przewijać, żeby dojść
    /// do przycisku zapisu. Widoczne zostaje to, co wypełnia się przy **każdym**
    /// zadaniu — nazwa, dzień, godziny — a rzadkie schodzą pod jeden przełącznik.
    /// Pole, które w dziewięciu zadaniach na dziesięć zostaje puste, jest w oknie
    /// kosztem, a nie możliwością.
    /// </remarks>
    [ObservableProperty]
    public partial bool ShowMore { get; set; }

    /// <summary>
    /// Pojedyncze sekcje pod paskiem ikon.
    /// </summary>
    /// <remarks>
    /// Każda ikona odsłania swoją rzecz, zamiast jednego przełącznika na wszystko:
    /// dopisanie terminu nie ma wywlekać rytmu, wagi i energii, których się nie
    /// dotyka. Sekcja z wypełnioną wartością otwiera się sama — ukryta wartość,
    /// która coś znaczy, jest gorsza od pustego pola na wierzchu.
    /// </remarks>
    [ObservableProperty]
    public partial bool ShowDeadline { get; set; }

    [ObservableProperty]
    public partial bool ShowReminder { get; set; }

    [ObservableProperty]
    public partial bool ShowPriority { get; set; }

    [ObservableProperty]
    public partial bool ShowEnergy { get; set; }

    [ObservableProperty]
    public partial bool ShowRepeat { get; set; }

    /// <summary>Podsumowanie schowanego: żeby zwinięte nie znaczyło „nie wiadomo co tam jest".</summary>
    public string MoreSummary
    {
        get
        {
            var parts = new List<string>();

            if (Deadline is { } deadline)
            {
                parts.Add($"termin {deadline:dd.MM}");
            }

            if (ReminderDay is not null || Leads.Any(w => w.IsChecked))
            {
                parts.Add("przypomnienie");
            }

            if (Weight != Priority.None)
            {
                parts.Add(SelectedPriority!.Label);
            }

            if (Energy != Energy.Unknown)
            {
                parts.Add(SelectedEnergyLevel!.Label);
            }

            if (Rhythm is not null)
            {
                parts.Add("powtarza się");
            }

            return parts.Count == 0 ? "termin, przypomnienie, waga, energia, rytm"
                : string.Join(" · ", parts);
        }
    }

    /// <summary>Co poszło nie tak przy zapisie. Puste, gdy poszło.</summary>
    [ObservableProperty]
    public partial string? Problem { get; set; }

    /// <summary>
    /// Czy zapis właśnie trwa.
    /// </summary>
    /// <remarks>
    /// Zapis wystąpienia serii potrafi zrobić więcej niż jeden wiersz: zmieniona nazwa
    /// albo pora jest decyzją o całej serii i dochodzi do dni, które już stoją w bazie.
    /// Przycisk bez odpowiedzi wyglądał wtedy dokładnie jak przycisk zepsuty — i był
    /// zgłaszany jako zepsuty. Napis i zablokowany przycisk mówią, że coś się dzieje;
    /// blokada chroni przy okazji przed drugim zapisem w środku pierwszego.
    /// </remarks>
    [ObservableProperty]
    public partial bool IsSaving { get; set; }

    partial void OnIsSavingChanged(bool value) => OnPropertyChanged(nameof(SaveLabel));

    public string SaveLabel => IsSaving ? "Zapisuję…" : "Zapisz";

    public bool HasProblem => !string.IsNullOrEmpty(Problem);

    /// <summary>
    /// Czy zadanie jest odhaczone.
    /// </summary>
    /// <remarks>
    /// Kwadracik przy nazwie stał dotąd pusty także przy zadaniu zrobionym — pokazywał
    /// więc nie stan, tylko sam siebie. Przy zadaniu odhaczonym gdzie indziej wyglądało
    /// to jak zgubione odhaczenie.
    /// </remarks>
    [ObservableProperty]
    public partial bool IsDone { get; set; }

    /// <summary>
    /// Wpisanie stanu ptaszka — <b>z powiadomieniem także wtedy, gdy się nie zmienił</b>.
    /// </summary>
    /// <remarks>
    /// Kwadracik przełącza się sam przy kliknięciu, a wiązanie jednokierunkowe poprawia
    /// go dopiero wtedy, gdy źródło powie, że coś się zmieniło. Dwa nieodhaczone zadania
    /// otwarte po sobie dają tę samą wartość, więc powiadomienia nie było i kwadracik
    /// zostawał taki, jakim zostawiło go poprzednie kliknięcie. Sam widok jest już na to
    /// odporny — ptaszek nie przyjmuje kliknięć, bierze je przycisk pod spodem — ale
    /// powiadomienie zostaje, bo to ono jest tu prawdą o stanie.
    /// </remarks>
    private void ShowDone(bool done)
    {
        IsDone = done;
        OnPropertyChanged(nameof(IsDone));
    }

    /// <summary>Czy okno pokazuje zadanie, które już istnieje.</summary>
    /// <remarks>
    /// Przy zakładaniu nie ma czego odhaczać, a przycisk „Zrobione" stojący obok
    /// „Zapisz" był pułapką: oba zamykają okno, więc pomyłki nie było jak zauważyć.
    /// </remarks>
    public bool IsExisting => _id != Guid.Empty;

    /// <summary>
    /// Czy okno mówi o <b>całej serii</b>, a nie o jednym dniu.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Ten sam formularz, inny cel zapisu. Rytm, pora, długość i przypomnienia znaczą
    /// to samo w obu przypadkach — różnią się wyłącznie tym, czego dotyczą — więc drugi
    /// formularz obok byłby drugim miejscem do utrzymywania tej samej rzeczy, a listy
    /// rodzajów rytmu rozjeżdżają się w takich parach przy pierwszej zmianie.
    /// </para>
    /// <para>
    /// Rozdzielone jest natomiast <b>wejście</b>, i to jest cała zmiana: nie da się
    /// patrzeć na jeden dzień i jednocześnie decydować o wszystkich. Dzień otwiera się
    /// z siatki, seria — przyciskiem „Cała seria…", który o tym mówi.
    /// </para>
    /// </remarks>
    [ObservableProperty]
    public partial bool IsSeries { get; set; }

    partial void OnIsSeriesChanged(bool value) => Cards();

    partial void OnIsOpenChanged(bool value) => Cards();

    /// <summary>Która karta jest teraz na ekranie — bo są dwie i wykluczają się.</summary>
    private void Cards()
    {
        OnPropertyChanged(nameof(IsTaskCard));
        OnPropertyChanged(nameof(IsSeriesCard));
        OnPropertyChanged(nameof(HasSeries));
    }

    /// <summary>Czy to karta jednego dnia należącego do serii.</summary>
    public bool HasSeries => !IsSeries && _series != Guid.Empty;

    /// <summary>
    /// Karta dnia i karta serii — dwie karty, nie jedna o dwóch trybach.
    /// </summary>
    /// <remarks>
    /// Model widoku jest wspólny i to jest świadome: rytm, pora, długość i przypomnienia
    /// znaczą w obu miejscach to samo, więc drugi formularz obok byłby drugim miejscem
    /// do utrzymywania tej samej rzeczy. <b>Widok</b> jest natomiast osobny, bo pytania
    /// są osobne. Karta dnia pyta „co z tym jednym dniem": ma ptaszek, termin, kosz.
    /// Karta serii pyta „czym ta rzecz jest za każdym razem" i pokazuje dni, które z niej
    /// wyszły. Jedna karta na oba pytania miała ptaszek, którym nie dało się nic odhaczyć,
    /// i kosz, po którym nie było wiadomo, co zabierze.
    /// </remarks>
    public bool IsTaskCard => IsOpen && !IsSeries;

    public bool IsSeriesCard => IsOpen && IsSeries;

    /// <summary>Zdanie o rytmie na karcie dnia — do czytania, nie do zmieniania.</summary>
    [ObservableProperty]
    public partial string? SeriesLabel { get; set; }

    /// <summary>Dni, które seria postawiła — do oglądania i do wejścia w którykolwiek.</summary>
    public ObservableCollection<SeriesDayRow> Days { get; } = [];

    /// <summary>Ile tych dni jest i ile z nich jeszcze przed nami.</summary>
    public string DaysLabel => Days.Count switch
    {
        0 => "Żadnego dnia jeszcze nie postawiono.",
        _ => $"{Days.Count} {Word(Days.Count)}, z tego {Days.Count(d => !d.IsPast)} przed nami",
    };

    private static string Word(int many) => many == 1 ? "dzień" : "dni";

    /// <summary>
    /// Wejście w jeden dzień z listy na karcie serii.
    /// </summary>
    /// <remarks>
    /// Karta serii odpowiada na pytanie „czym ta rzecz jest za każdym razem", a dzień
    /// z listy na pytanie „a co z tym jednym" — więc wejście w dzień podmienia kartę
    /// na kartę dnia. Bez tego lista byłaby wyłącznie do czytania, a najczęstszy powód,
    /// żeby na nią patrzeć, jest taki, że z jednym z tych dni trzeba coś zrobić.
    /// </remarks>
    [RelayCommand]
    private async Task OpenDayAsync(SeriesDayRow? row)
    {
        if (row is null)
        {
            return;
        }

        if (await edit.ByIdAsync(row.Id) is { } task)
        {
            await LoadAsync(task);
            return;
        }

        Problem = "Tego dnia już nie ma.";
        OnPropertyChanged(nameof(HasProblem));
    }

    /// <summary>Zgłoszenie tego, co zmienia się razem z otwartym zadaniem.</summary>
    /// <remarks>
    /// Trzy odpowiedzi z jednego wczytania — rozdzielone po wywołaniach rozjechałyby się
    /// przy pierwszym dołożonym wczytaniu, a rozjazd widać dopiero z ekranu.
    /// </remarks>
    private void Announce()
    {
        OnPropertyChanged(nameof(IsExisting));
        OnPropertyChanged(nameof(IsOccurrence));
        OnPropertyChanged(nameof(TrashLabel));
    }

    /// <summary>Czy to, co widać w oknie, jest wystąpieniem serii.</summary>
    public bool IsOccurrence => IsExisting && _openedRhythm;

    /// <summary>
    /// Podpis przycisku, który zabiera — i to jest cała różnica między jednym razem
    /// a całą serią.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Regułę niesie zawsze najnowsze wystąpienie, więc wyrzucenie tego zadania
    /// wyrzuca razem z nim cały rytm. Na liście pulpitu mówiło to menu podręczne —
    /// osobną pozycją „Usuń cały rytm" obok „Pomiń to wystąpienie". W oknie szczegółu
    /// nie mówiło tego nic, a <b>na telefonie okno szczegółu jest jedyną drogą</b>:
    /// „Do kosza" przy pierwszym wystąpieniu kasowało serię, zanim zdążyła się zacząć.
    /// </para>
    /// <para>
    /// Domyślnie więc ten jeden raz, nie seria. Kasowanie serii zostaje możliwe, ale
    /// stoi przy rytmie, pod własną nazwą — bo jest rzadsze i nieodwracalne w tym
    /// sensie, że przyszłych wystąpień nie ma skąd odtworzyć.
    /// </para>
    /// </remarks>
    public string TrashLabel => IsOccurrence ? "Pomiń to wystąpienie" : "Do kosza";

    [ObservableProperty]
    public partial DateTimeOffset? Deadline { get; set; }

    /// <summary>
    /// Dzień i pora przypomnienia osobno, bo wybiera się je osobno. Złożenie w chwilę
    /// dzieje się przy zapisie — <see cref="ReminderAt"/>.
    /// </summary>
    [ObservableProperty]
    public partial DateTimeOffset? ReminderDay { get; set; }

    [ObservableProperty]
    public partial TimeSpan? ReminderTime { get; set; }

    /// <summary>
    /// Wyprzedzenia zadania z godziną: ile przed nią ma się odezwać. Kilka naraz,
    /// bo jedno rzadko wystarcza — dobę wcześniej, żeby się przygotować, i kwadrans
    /// wcześniej, żeby wyjść.
    /// </summary>
    /// <remarks>
    /// Lista trzyma gotowy zestaw **oraz** to, co zadanie ma zapisane, także spoza
    /// zestawu. Dopisane ręcznie wskakuje na swoje miejsce w kolejności czasu, więc
    /// nie ma dwóch sposobów na to samo wyprzedzenie.
    /// </remarks>
    public ObservableCollection<LeadChoice> Leads { get; } = [];

    /// <summary>Zestaw pod ręką. Reszta dopisywana polem obok, bez zaśmiecania listy.</summary>
    private static readonly int[] Presets = [0, 5, 15, 30, 60, 60 * 24];

    /// <summary>Liczba dziesiętna z tego samego powodu co odstęp rytmu: NumericUpDown.</summary>
    [ObservableProperty]
    public partial decimal? CustomLead { get; set; } = 10;

    [ObservableProperty]
    public partial LeadUnitChoice? SelectedLeadUnit { get; set; } = LeadUnitChoice.All[0];

    public IReadOnlyList<LeadUnitChoice> LeadUnits => LeadUnitChoice.All;

    /// <summary>
    /// Czy zadanie ma godzinę. Wyprzedzenia liczą się **od niej**, więc bez godziny
    /// nie ma od czego — wtedy okno pokazuje przypomnienie z własnym dniem i porą.
    /// </summary>
    public bool HasTime => DoTime is not null;

    [ObservableProperty]
    public partial PriorityChoice? SelectedPriority { get; set; } = PriorityChoice.All[0];

    /// <summary>Liczba dziesiętna z tego samego powodu co odstęp rytmu: NumericUpDown.</summary>
    [ObservableProperty]
    public partial decimal? EstimatedMinutes { get; set; }

    [ObservableProperty]
    public partial EnergyLevelChoice? SelectedEnergyLevel { get; set; } = EnergyLevelChoice.All[0];

    // --- rytm ----------------------------------------------------------------

    [ObservableProperty]
    public partial RepeatChoice? SelectedRepeat { get; set; } = RepeatChoice.All[0];

    /// <summary>
    /// Liczby dziesiętne, nie całkowite — <c>NumericUpDown</c> operuje na
    /// <see cref="decimal"/>, a powiązanie kompilowane nie zamienia typu za nas.
    /// Zamiana na liczbę całkowitą dzieje się przy budowaniu reguły.
    /// </summary>
    [ObservableProperty]
    public partial decimal Interval { get; set; } = 1;

    [ObservableProperty]
    public partial bool Monday { get; set; }

    [ObservableProperty]
    public partial bool Tuesday { get; set; }

    [ObservableProperty]
    public partial bool Wednesday { get; set; }

    [ObservableProperty]
    public partial bool Thursday { get; set; }

    [ObservableProperty]
    public partial bool Friday { get; set; }

    [ObservableProperty]
    public partial bool Saturday { get; set; }

    [ObservableProperty]
    public partial bool Sunday { get; set; }

    [ObservableProperty]
    public partial decimal? DayOfMonth { get; set; }

    [ObservableProperty]
    public partial AnchorChoice? SelectedAnchor { get; set; } = AnchorChoice.All[0];

    [ObservableProperty]
    public partial MissedChoice? SelectedMissed { get; set; } = MissedChoice.All[0];

    [ObservableProperty]
    public partial EndChoice? SelectedEnd { get; set; } = EndChoice.All[0];

    /// <summary>
    /// Ile wystąpień **jeszcze** zostało, licząc to bieżące.
    /// </summary>
    /// <remarks>
    /// Licznik pozostałych, nie łączna liczba od początku: reguła mieszka na wystąpieniu
    /// i każde kolejne dostaje ją pomniejszoną o jeden. Stan serii siedzi więc w samym
    /// wystąpieniu i nie wymaga liczenia historii — co przy synchronizacji, gdzie
    /// historia bywa niekompletna, byłoby zawodne. Skutek widoczny w oknie: po każdym
    /// odhaczeniu liczba jest o jeden mniejsza i tak ma być.
    /// </remarks>
    [ObservableProperty]
    public partial decimal? Occurrences { get; set; }

    /// <summary>Ostatni dzień, w którym wolno wypaść wystąpieniu.</summary>
    [ObservableProperty]
    public partial DateTimeOffset? RhythmEnd { get; set; }

    public IReadOnlyList<RepeatChoice> Repeats => RepeatChoice.All;

    public IReadOnlyList<AnchorChoice> Anchors => AnchorChoice.All;

    public IReadOnlyList<MissedChoice> Missed => MissedChoice.All;

    public IReadOnlyList<EndChoice> Ends => EndChoice.All;

    public IReadOnlyList<PriorityChoice> Priorities => PriorityChoice.All;

    public IReadOnlyList<EnergyLevelChoice> Energies => EnergyLevelChoice.All;

    /// <summary>
    /// Rytm zdaniem, nie formularzem. Sześć pól da się wypełnić źle i nie zauważyć;
    /// zdanie da się przeczytać i od razu wiedzieć, czy to jest to, o co chodziło.
    /// </summary>
    public string Summary
    {
        get
        {
            var rule = BuildRule(out var problem);

            // Reguła niepełna nie może pokazywać się jako „nie powtarza się" — wybrałaś
            // „co tydzień", a zdanie mówiłoby, że rytmu nie ma. Zdanie musi mówić prawdę
            // o tym, co jest na ekranie, także wtedy, gdy na ekranie czegoś brakuje.
            return problem is not null ? problem : RecurrenceText.Describe(rule);
        }
    }

    /// <summary>
    /// Wybory z list, czytane odpornie na puste.
    /// </summary>
    /// <remarks>
    /// Pola wyboru **mogą** nie mieć nic wybranego — kontrolka potrafi wpisać pustkę
    /// przy składaniu i przy podmianie listy — a typ mówił, że nie mogą. Sięgnięcie
    /// po <c>.Kind</c> na pustce rzucało wyjątek przed pierwszą linijką, którą cokolwiek
    /// zapisuje: polecenie zapisu kończyło się **niczym**. Bez zapisu, bez komunikatu,
    /// bez wpisu w dzienniku, z otwartym oknem wyglądającym jak przed kliknięciem.
    /// </remarks>
    /// <summary>Zmiany pojedynczych wystąpień wczytanego rytmu. Karta ich nie rusza.</summary>
    private IReadOnlyList<RecurrenceChange> _changes = [];

    /// <summary>
    /// Pora i długość <b>serii</b>, tak jak stały w regule przy otwarciu karty.
    /// </summary>
    /// <remarks>
    /// Karta pokazuje porę i długość <b>tego wystąpienia</b>, a od przeciągnięcia po
    /// siatce bywają one inne niż w serii. Bez zapamiętania tych dwóch wartości każdy
    /// zapis karty — także poprawienie samego tytułu — przepisywałby wyjątek jednego dnia
    /// na cały rytm. Do reguły idą stąd tylko wtedy, gdy pola w karcie zostały ruszone.
    /// </remarks>
    private TimeOnly? _rhythmTime;

    private int? _rhythmMinutes;

    /// <summary>Pora i długość wystąpienia przy otwarciu karty — do rozpoznania zmiany.</summary>
    private TimeSpan? _openedTime;

    private decimal? _openedMinutes;

    private RecurrenceKind? Rhythm => SelectedRepeat?.Kind;

    private Priority Weight => SelectedPriority?.Value ?? Priority.None;

    private Energy Energy => SelectedEnergyLevel?.Value ?? Energy.Unknown;

    public bool IsRepeating => Rhythm is not null;

    public bool NeedsInterval => Rhythm
        is RecurrenceKind.EveryNDays or RecurrenceKind.Weekly
        or RecurrenceKind.Monthly or RecurrenceKind.Yearly;

    public bool NeedsWeekdays => Rhythm == RecurrenceKind.Weekly;

    public bool NeedsDayOfMonth => Rhythm == RecurrenceKind.Monthly;

    public bool NeedsOccurrences => IsRepeating && SelectedEnd?.Value == RepeatEnd.AfterCount;

    public bool NeedsEndDate => IsRepeating && SelectedEnd?.Value == RepeatEnd.OnDate;

    public event EventHandler? Saved;

    /// <summary>
    /// Drzewko miejsc: obszary z zagnieżdżonymi projektami.
    /// </summary>
    /// <remarks>
    /// Dociągane przy każdym otwarciu, bo obszary i projekty zmienia się na osobnym
    /// ekranie — zapamiętana lista zrobiłaby się nieprawdziwa dokładnie wtedy, gdy
    /// ktoś właśnie założył projekt i chce do niego coś wrzucić.
    /// </remarks>
    private async Task LoadSlotsAsync()
    {
        var tree = ProjectTree.Build(await areas.ActiveAsync(), await projects.ActiveAsync());

        Placements.Clear();
        foreach (var row in tree)
        {
            Placements.Add(PlacementChoice.From(row));
        }
    }

    /// <summary>
    /// Otwarcie szczegółu. Obszary dociągane przy każdym otwarciu, bo lista bywa
    /// zmieniana na osobnym ekranie i zapamiętana zrobiłaby się nieprawdziwa.
    /// </summary>
    public async Task LoadAsync(TaskItem task)
    {
        ArgumentNullException.ThrowIfNull(task);

        await LoadSlotsAsync();

        // Reguła z serii, nie z zadania. Wystąpienie serii nie nosi już reguły, więc
        // czytana z niego dawałaby „nie powtarza się" przy każdym rytmie — na ekranie,
        // który służy do zmieniania właśnie tego.
        Load(task, await edit.RuleOfAsync(task));
    }

    /// <summary>
    /// Nowe zadanie na wskazany dzień i godzinę — stąd otwiera je kliknięcie w pustą
    /// siatkę kalendarza.
    /// </summary>
    /// <remarks>
    /// Zadanie powstaje dopiero przy zapisie, nie przy otwarciu okna. Utworzone
    /// z góry zostawiałoby po zamknięciu bez zapisu pusty wpis w skrzynce — czyli
    /// karę za rozmyślenie się.
    /// </remarks>
    /// <param name="time">
    /// Godzina z siatki. <c>null</c> znaczy „bez godziny" — tak przychodzi plusik
    /// z kafelka, który wskazuje dzień i nic poza nim. Wpisana z góry byłaby decyzją,
    /// której nikt nie podjął, a w widoku miesiąca wpis bez pory jest znacznikiem dnia.
    /// </param>
    public async Task NewAsync(DateOnly day, TimeOnly? time)
    {
        await LoadSlotsAsync();

        _loading = true;
        _id = Guid.Empty;
        Problem = null;
        OnPropertyChanged(nameof(HasProblem));

        Title = string.Empty;
        Note = string.Empty;
        SeriesLabel = null;
        _series = Guid.Empty;
        IsSeries = false;
        ShowDone(false);
        Deadline = null;
        ReminderDay = null;
        ReminderTime = null;
        SelectedPriority = Priorities[0];
        SelectedEnergyLevel = Energies[0];
        EstimatedMinutes = null;
        SelectedPlacement = Placements.FirstOrDefault();
        LoadRule(null);

        // Nowe zadanie z godziny na siatce ma domyślnie odezwać się o tej godzinie.
        // Wpisanie czegoś w kalendarz i niedowiedzenie się o tym jest najczęstszym
        // sposobem na przegapienie — a odznaczenie kosztuje jedno kliknięcie.
        //
        // Bez godziny nie ma „o tej godzinie", więc i przypomnienia nie ma: dzień bez
        // pory znaczy rano, a rano nie jest chwilą, o którą ktoś prosił.
        LoadLeads(time is null ? [] : [0]);

        DoDate = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), clock.Now.Offset);
        DoTime = time?.ToTimeSpan();

        // Bez końca i bez długości: pół godziny to sposób **rysowania** bloku bez
        // oszacowania, a nie oszacowanie. Wpisane tu z góry zapisałoby się jako
        // decyzja, której nikt nie podjął.
        EndTime = null;

        _loading = false;
        _openedRhythm = false;
        ShowMore = false;
        ShowDeadline = false;
        ShowReminder = false;
        ShowPriority = false;
        ShowEnergy = false;
        ShowRepeat = false;
        Refresh();
        Announce();
        IsOpen = true;
    }

    public void Load(TaskItem task, RecurrenceRule? rule = null)
    {
        ArgumentNullException.ThrowIfNull(task);

        rule ??= task.Recurrence;

        _loading = true;
        Problem = null;
        OnPropertyChanged(nameof(HasProblem));
        _id = task.Id;
        SharedCalendarId = task.SharedCalendarId;
        SharedEventId = task.SharedEventId;
        Title = task.Title;
        Note = task.Note ?? string.Empty;
        DoDate = ToOffset(task.DoDate);
        Deadline = ToOffset(task.Deadline);
        ReminderDay = task.ReminderAt is { } r ? ToOffset(DateOnly.FromDateTime(r.DateTime)) : null;
        ReminderTime = task.ReminderAt?.TimeOfDay;
        LoadLeads(task.ReminderLeads);
        ShowDone(task.State == TaskState.Done);
        SelectedPriority = Priorities.First(p => p.Value == task.Priority);
        EstimatedMinutes = task.EstimatedMinutes;
        DoTime = task.DoTime?.ToTimeSpan();
        _openedTime = DoTime;
        _openedMinutes = EstimatedMinutes;
        // Projekt ma pierwszeństwo przed samym obszarem: gdy zadanie należy do projektu,
        // wskazanie na obszar mówiłoby mniej, niż aplikacja wie — i zapis odpiąłby projekt.
        SelectedPlacement =
            Placements.FirstOrDefault(m => task.ProjectId is { } p && m.ProjectId == p)
            ?? Placements.FirstOrDefault(m => m.ProjectId is null && m.AreaId == task.AreaId);

        // Koniec z początku i długości — nie ma go w modelu, bo byłby drugą prawdą
        // o tej samej rzeczy.
        // Koniec **tylko** z prawdziwej długości. Doliczany z domyślnych trzydziestu
        // minut wyglądał jak wpisana wartość i przy pierwszym dotknięciu pola wracał
        // do bazy jako oszacowanie, którego nikt nie podał — zadanie na piętnaście
        // minut robiło się trzydziestominutowe samo z siebie. Aplikacja nie ma prawa
        // zmyślać długości: brak oszacowania to brak, a nie „pewnie pół godziny".
        EndTime = task.DoTime is { } start && task.EstimatedMinutes is { } length
            ? WithinDay(start.ToTimeSpan() + TimeSpan.FromMinutes(length))
            : null;
        SelectedEnergyLevel = Energies.First(e => e.Value == task.Energy);
        // Edytor rytmu wypełniany **tylko przy zadaniu bez serii** — bo tam rytm się
        // nadaje i tam karta jest jedynym miejscem, w którym serię da się założyć.
        // Wystąpienie serii dostaje zamiast edytora zdanie o rytmie i drogę do serii:
        // rytm jest własnością serii, a nie tego jednego wtorku.
        LoadRule(task.SeriesId is null ? rule : null);
        SeriesLabel = rule is null ? null : RecurrenceText.Describe(rule);

        _series = task.SeriesId ?? Guid.Empty;
        IsSeries = false;

        _loading = false;
        _openedRhythm = rule is not null;
        Announce();

        // Po wczytaniu pól, nie przy podstawianiu odbicia: „czy w ogóle o tym mówić"
        // pyta o dzień wykonania i termin, a te wpisywane są niżej. Zgłoszone wcześniej
        // odpowiadałyby o poprzednio otwartym zadaniu.
        OnPropertyChanged(nameof(CanShowToPerson));
        OnPropertyChanged(nameof(MentionShowToPerson));
        OnPropertyChanged(nameof(ShowToPersonProblem));
        ShowMore = Deadline is not null
            || ReminderDay is not null
            || Leads.Any(w => w.IsChecked)
            || Rhythm is not null
            || Weight != Priority.None;

        // Rytm rozwinięty od razu przy zadaniu, które go niesie — i zwinięty przy każdym
        // innym. Zwinięty przy serii karta nie różniła się niczym od karty zwykłego
        // zadania: nic na niej nie mówiło, że za tym jednym dniem stoi seria, a cały ten
        // błąd wziął się właśnie z tego. Ustawiane wprost także po to, żeby sekcja nie
        // zostawała otwarta po poprzednio oglądanym zadaniu.
        ShowRepeat = Rhythm is not null;

        Refresh();
        IsOpen = true;
    }

    private void LoadRule(RecurrenceRule? rule)
    {
        SelectedRepeat = Repeats.First(r => r.Kind == rule?.Kind);
        Interval = rule?.Interval ?? 1;
        DayOfMonth = rule?.DayOfMonth;
        SelectedAnchor = Anchors.First(a => a.Value == (rule?.Anchor ?? RecurrenceAnchor.FromScheduled));

        // Accumulate nie ma pozycji na liście (spec 13.2 pkt 1), więc zadanie
        // przyniesione z drugiego urządzenia pokazuje się jako Carry. Zapisanie
        // szczegółu zmieni je na Carry — i to jest zamierzone, bo tak brzmi to,
        // co widać na ekranie.
        SelectedMissed = Missed.FirstOrDefault(m => m.Value == rule?.OnMissed) ?? Missed[0];

        // Koniec serii: jedno pytanie w oknie, dwa pola w modelu. Data wygrywa nad liczbą,
        // gdyby zapis z innej wersji aplikacji niósł oba — bo jest odpowiedzią mocniejszą:
        // mówi dzień, a nie „tyle razy, ile zostało".
        SelectedEnd = Ends.First(k => k.Value == (rule switch
        {
            { Until: not null } => RepeatEnd.OnDate,
            { Count: not null } => RepeatEnd.AfterCount,
            _ => RepeatEnd.Never,
        }));

        Occurrences = rule?.Count;
        RhythmEnd = ToOffset(rule?.Until);

        // Zmiany pojedynczych wystąpień — odwołane, przełożone, dłuższe — przechodzą
        // przez kartę nietknięte. Karta odpowiada na pytanie „czym ta rzecz jest",
        // a nie „co się stanie z tą jedną środą"; złożenie reguły od nowa bez nich
        // kasowałoby je przy każdym zapisie czegokolwiek innego.
        _changes = rule?.Changes ?? [];
        _rhythmTime = rule?.Time;
        _rhythmMinutes = rule?.Minutes;

        var days = rule?.DaysOfWeek ?? Weekdays.None;
        Monday = days.Includes(DayOfWeek.Monday);
        Tuesday = days.Includes(DayOfWeek.Tuesday);
        Wednesday = days.Includes(DayOfWeek.Wednesday);
        Thursday = days.Includes(DayOfWeek.Thursday);
        Friday = days.Includes(DayOfWeek.Friday);
        Saturday = days.Includes(DayOfWeek.Saturday);
        Sunday = days.Includes(DayOfWeek.Sunday);
    }

    public void Close()
    {
        _ = log.RecordAsync("Zadanie: zamknięcie okna bez zapisu", Title);
        IsSeries = false;
        IsOpen = false;
    }

    /// <summary>Dni serii na jej ekran — w kolejności dni, od najstarszego.</summary>
    private async Task LoadDaysAsync()
    {
        var today = clock.Today;

        // Najpierw odczyt, potem podmiana — zob. NowViewModel.
        var days = (await edit.OccurrencesOfAsync(_series))
            .OrderBy(t => t.DoDate ?? DateOnly.MaxValue)
            .ToList();

        Days.Clear();

        foreach (var day in days)
        {
            Days.Add(SeriesDayRow.From(day, today));
        }

        OnPropertyChanged(nameof(DaysLabel));
    }

    /// <summary>
    /// Otwarcie <b>serii</b>, do której należy otwarty dzień.
    /// </summary>
    /// <remarks>
    /// Pola wypełnia szablon i reguła serii, nie zadanie: zadanie bywa dniem
    /// przestawionym wyjątkowo, a tu mówi się o tym, co seria robi za każdym razem.
    /// </remarks>
    public async Task OpenSeriesAsync()
    {
        if (_series == Guid.Empty)
        {
            return;
        }

        if (await edit.SeriesByIdAsync(_series) is not { } one)
        {
            Problem = "Tej serii już nie ma.";
            OnPropertyChanged(nameof(HasProblem));
            return;
        }

        await LoadSlotsAsync();
        await LoadDaysAsync();

        _loading = true;

        var template = one.Template;

        Title = template.Title;
        Note = template.Note ?? string.Empty;
        ShowDone(false);
        Deadline = null;
        ReminderDay = null;
        ReminderTime = null;
        SelectedPriority = Priorities.First(p => p.Value == template.Priority);
        SelectedEnergyLevel = Energies.First(e => e.Value == template.Energy);
        EstimatedMinutes = template.EstimatedMinutes;
        DoDate = new DateTimeOffset(one.Starts.ToDateTime(TimeOnly.MinValue), clock.Now.Offset);
        DoTime = template.DoTime?.ToTimeSpan();
        EndTime = null;

        LoadLeads(template.Leads ?? []);
        LoadRule(one.Rule);

        _loading = false;
        _openedRhythm = true;

        IsSeries = true;
        ShowRepeat = true;
        Refresh();
        Announce();
        IsOpen = true;

        await log.RecordAsync("Seria: otwarcie", Title);
    }

    /// <summary>
    /// Koniec serii na dziś: to, co dziś i wcześniej, zostaje — dalszych dni nie będzie.
    /// </summary>
    /// <remarks>
    /// Najczęstszy koniec rytmu wygląda właśnie tak: dzisiejsze się odbędzie, a potem
    /// już nie. Data końca w regule <b>i</b> nagrobki na dniach postawionych dalej —
    /// sama data zatrzymałaby dokładanie, ale zostawiłaby na siatce dni postawione
    /// wcześniej, czyli odpowiedziałaby „już nie będzie" na ekranie, na którym widać,
    /// że będzie.
    /// </remarks>
    /// <summary>
    /// Przywrócenie dni, których rytm chce, a których nie ma.
    /// </summary>
    /// <remarks>
    /// Naprawa po szkodzie, którą robiła zmiana rytmu: przyszłe dni szły do kosza
    /// i nie wracały, bo dopełnianie widziało nagrobek pod tą samą datą i uznawało
    /// dzień za zajęty. Przyczyna jest zamknięta, ale nagrobki już postawione zostają
    /// i seria bez przyszłych dni nie naprawi się sama.
    ///
    /// Z ręki, bo automat wskrzeszałby przy okazji każdy dzień pominięty świadomie.
    /// </remarks>
    public async Task ReviveWindowAsync()
    {
        if (_series == Guid.Empty)
        {
            return;
        }

        var back = await edit.ReviveSeriesWindowAsync(_series);

        await log.RecordAsync("Seria: przywrócenie dni", $"{Title} — {back} dni");

        await LoadDaysAsync();
        Refresh();

        Saved?.Invoke(this, EventArgs.Empty);
    }

    public async Task EndSeriesAsync()
    {
        if (_series == Guid.Empty)
        {
            return;
        }

        var gone = await edit.EndSeriesAsync(_series, clock.Today);

        await log.RecordAsync("Seria: koniec na dziś", $"{Title} — {gone} dni zabranych");

        // Reguła wczytana od nowa, bo zyskała datę końca: bez tego ekran pokazywałby
        // rytm bez końca zaraz po tym, jak się go zakończyło.
        if (await edit.SeriesByIdAsync(_series) is { } one)
        {
            _loading = true;
            LoadRule(one.Rule);
            _loading = false;
        }

        await LoadDaysAsync();
        Refresh();

        Saved?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Skasowanie całej serii z jej ekranu.
    /// </summary>
    /// <remarks>
    /// Rytm znika, historia zostaje: dni minione i odhaczone są zapisem tego, co się
    /// wydarzyło, i nie przestają być prawdą przez to, że rytmu już nie ma. Nagrobek
    /// dostaje seria i to, co stało jeszcze przed nami.
    /// </remarks>
    public async Task DropSeriesAsync()
    {
        if (_series == Guid.Empty)
        {
            return;
        }

        var gone = await edit.DropSeriesAsync(_series);

        await log.RecordAsync("Seria: skasowanie", $"{Title} — {gone} dni do kosza");

        IsSeries = false;
        IsOpen = false;
        Saved?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Zapis szczegółu.
    /// </summary>
    /// <remarks>
    /// <b>Publiczna i wołana wprost z okna</b>, a nie przez polecenie. Kliknięcie
    /// w „Zapisz" nie robiło nic i nie zostawiało śladu nawet w pierwszej linijce tej
    /// metody — czyli warstwa poleceń nie doprowadzała do niej wcale. Polecenie
    /// asynchroniczne ma własny warunek wykonalności i własne pilnowanie
    /// jednoczesności; jedno i drugie potrafi cicho odmówić, a odmowa wygląda
    /// dokładnie jak martwy przycisk. Droga bez pośrednika jest krótsza o wszystko,
    /// czego tu nie potrzebujemy.
    /// </remarks>
    public async Task SaveAsync()
    {
        // Ślad **przed** wszystkim innym. Do dziś pierwszą rzeczą w tym poleceniu było
        // budowanie reguły rytmu, i to poza blokiem chroniącym: wyjątek stamtąd nie
        // miał dokąd trafić, bo polecenie wołane jest bez oczekiwania na wynik.
        await log.RecordAsync("Zadanie: polecenie zapisu", Title);

        string? problem;
        RecurrenceRule? rule;

        try
        {
            rule = BuildRule(out problem);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Problem = e.Message;
            OnPropertyChanged(nameof(HasProblem));

            await log.RecordAsync(
                "Zadanie: zapis", Title, ActivityLevel.Problem,
                $"budowanie rytmu: {e.GetType().Name}: {e.Message}");

            return;
        }

        if (problem is not null)
        {
            // Do dziś była tu cicha odmowa: przycisk klikał, okno zostawało otwarte
            // i nic nie mówiło dlaczego. Zdanie podsumowujące rytm bywa niżej,
            // poza widokiem, więc powód idzie także tutaj.
            Problem = problem;
            OnPropertyChanged(nameof(HasProblem));
            await log.RecordAsync("Zadanie: zapis", Title, ActivityLevel.Problem, problem);
            return;
        }

        if (IsSaving)
        {
            // Drugie naciśnięcie w środku pierwszego zapisu. Odmowa cicha, bo ekran
            // mówi już „Zapisuję…" — a drugie przejście przez tę metodę potrafiłoby
            // zapisać stan z połowy pierwszego.
            return;
        }

        IsSaving = true;

        // Ile to trwało — do dziennika. Zapis wystąpienia serii bywa droższy niż jeden
        // wiersz, a „bardzo powoli" bez liczby nie mówi, gdzie szukać: zgadywanie
        // kosztowało w tym projekcie już dwie rundy.
        var started = System.Diagnostics.Stopwatch.StartNew();

        try
        {
            // ——— Zapis serii ————————————————————————————————————————————————————
            //
            // Tu i tylko tu zmiana rozchodzi się na dni, które jeszcze przed nami.
            // Jest to czynność droga — okno serii bywa kilkudziesięciowierszowe — więc
            // ma być czynnością proszoną, a nie skutkiem ubocznym zapisania jednego dnia.
            if (IsSeries)
            {
                if (rule is null)
                {
                    Problem = "Seria bez rytmu nie jest serią — na koniec serii jest własny przycisk.";
                    OnPropertyChanged(nameof(HasProblem));
                    return;
                }

                await edit.SaveSeriesAsync(
                    _series,
                    new SeriesTemplate(
                        Title.Trim(),
                        string.IsNullOrWhiteSpace(Note) ? null : Note,
                        SelectedPlacement?.AreaId,
                        SelectedPlacement?.ProjectId,
                        null,
                        DoTime is { } at ? TimeOnly.FromTimeSpan(at) : null,
                        Minutes(),
                        Weight,
                        Energy,
                        null,
                        SelectedLeads()),
                    rule);

                await log.RecordAsync(
                    "Seria: zapis", $"{Title} — {RecurrenceText.Describe(rule)}");

                IsSeries = false;
                IsOpen = false;
                Saved?.Invoke(this, EventArgs.Empty);
                return;
            }

            if (_id == Guid.Empty)
            {
                if (string.IsNullOrWhiteSpace(Title))
                {
                    Problem = "Nowe zadanie potrzebuje nazwy.";
                    OnPropertyChanged(nameof(HasProblem));

                    await log.RecordAsync(
                        "Zadanie: zapis", "bez nazwy", ActivityLevel.Problem,
                        "Nowe zadanie zapisane bez nazwy nie powstaje.");

                    return;
                }

                _id = await inbox.CaptureAsync(Title);
            }

            await edit.ApplyAsync(_id, new TaskEdit(
                Title,
                string.IsNullOrWhiteSpace(Note) ? null : Note,
                ToDate(DoDate),
                ToDate(Deadline),
                ReminderAt(),
                rule,
                Weight,
                Minutes(),
                Energy,
                SelectedPlacement?.AreaId,
                DoTime is { } time ? TimeOnly.FromTimeSpan(time) : null,
                SelectedLeads()));

            // Projekt osobnym wywołaniem, a nie kolejnym polem edycji: pole typu
            // Guid? nie umie odróżnić „zostaw jak jest" od „wyjmij z projektu",
            // a drzewko zawsze wyraża pełną decyzję o obu.
            if (SelectedPlacement is { } slot)
            {
                await edit.SetProjectAsync(_id, slot.ProjectId);
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // **Każdy** wyjątek, nie wybrane rodzaje. Polecenie wołane jest bez
            // oczekiwania na wynik, więc rodzaj spoza listy nie miał dokąd trafić:
            // znikał bez śladu, a okno zostawało otwarte bez słowa wyjaśnienia.
            Problem = e.Message;
            OnPropertyChanged(nameof(HasProblem));

            await log.RecordAsync(
                "Zadanie: zapis", Title, ActivityLevel.Problem,
                $"{e.GetType().Name}: {e.Message}");

            return;
        }
        finally
        {
            // Zawsze, także po wyjściu z powodu kłopotu: przycisk zablokowany na
            // zawsze byłby gorszy od przycisku bez odpowiedzi.
            IsSaving = false;
        }

        // Ślad także po udanym zapisie: „zapisało się, ale nie widać" i „nie zapisało
        // się" wyglądają na ekranie tak samo, a to dwie różne rzeczy do zrobienia.
        await log.RecordAsync(
            "Zadanie: zapis",
            $"{Title} — dzień {ToDate(DoDate)?.ToString("yyyy-MM-dd") ?? "brak"}, "
                + $"godzina {(DoTime is { } g ? g.ToString(@"hh\:mm") : "brak")}, "
                + $"miejsce {SelectedPlacement?.Label ?? "brak"}, "
                + $"{started.ElapsedMilliseconds} ms");

        IsOpen = false;
        Saved?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Długość zadania w minutach.
    /// </summary>
    /// <remarks>
    /// Godzina zakończenia jest ważniejsza od ręcznego oszacowania, bo została wpisana
    /// przy tym samym dniu i tej samej godzinie — a oszacowanie mogło zostać z innego
    /// planu. Koniec przed początkiem znaczy przejście przez północ.
    /// </remarks>
    private int? Minutes() => EstimatedMinutes is { } minutes ? (int)minutes : null;

    /// <summary>
    /// Długość i godzina zakończenia trzymane zgodnie.
    /// </summary>
    /// <remarks>
    /// To jest jedna wartość pokazana na dwa sposoby, więc zmiana każdego z nich
    /// przelicza drugi. Do dziś koniec wygrywał przy zapisie — a koniec wpisuje się
    /// sam, jako pół godziny od początku. Wpisanie „15 minut" w polu długości znikało
    /// więc bez śladu, zastąpione trzydziestoma z pola, którego nikt nie dotykał.
    /// </remarks>
    partial void OnEndTimeChanged(TimeSpan? value)
    {
        if (_loading || _matching || DoTime is not { } start || value is not { } end)
        {
            return;
        }

        var length = end > start
            ? end - start
            : end + TimeSpan.FromDays(1) - start;

        _matching = true;
        EstimatedMinutes = Math.Max(1, (int)length.TotalMinutes);
        _matching = false;
    }

    partial void OnEstimatedMinutesChanged(decimal? value)
    {
        if (_loading || _matching || DoTime is not { } start || value is not { } minutes)
        {
            return;
        }

        _matching = true;
        EndTime = WithinDay(start + TimeSpan.FromMinutes((double)Math.Max(1, minutes)));
        _matching = false;
    }

    partial void OnDoTimeChanged(TimeSpan? value)
    {
        // Poza blokadami, bo lista wyprzedzeń pojawia się i znika razem z godziną,
        // także przy wczytywaniu.
        OnPropertyChanged(nameof(HasTime));

        // Godzina wpisana zadaniu, które żadnego przypomnienia nie ma, włącza to
        // o czasie. Zaplanowanie czegoś na konkretną porę i niedowiedzenie się o niej
        // jest najczęstszym sposobem na przegapienie.
        if (!_loading && value is not null && !Leads.Any(w => w.IsChecked))
        {
            Append(0).IsChecked = true;
            Refresh();
        }

        // Zabrana godzina gasi wyprzedzenia od razu na ekranie, a nie dopiero w bazie
        // przy zapisie. Kwadraciki schowane, ale wciąż zaznaczone, pokazywałyby przy
        // ponownym wpisaniu godziny stan, którego zadanie już nie ma.
        if (!_loading && value is null)
        {
            foreach (var lead in Leads)
            {
                lead.IsChecked = false;
            }

            Refresh();
        }

        if (_loading || _matching || value is not { } start)
        {
            return;
        }

        // Przy pustej długości koniec zostaje pusty — patrz wyżej.
        if (EstimatedMinutes is not { } minutes)
        {
            return;
        }

        _matching = true;
        EndTime = WithinDay(start + TimeSpan.FromMinutes((double)minutes));
        _matching = false;
    }

    /// <summary>Blokada wzajemnego przeliczania, żeby nie goniło się w kółko.</summary>
    private bool _matching;

    /// <summary>Pora doby z chwili, która mogła przekroczyć północ.</summary>
    /// <remarks>
    /// <para>
    /// Pole godziny pokazuje **porę doby**, a długość zadania potrafi tę dobę przekroczyć:
    /// 22:30 i sto pięćdziesiąt minut daje 25:00, a to nie jest żadna godzina. Taka wartość
    /// dochodziła dotąd do pola bez zmiany i na Androidzie wywracała kartę przy dotknięciu —
    /// tarcza systemu żąda pory doby i na 25:00 rzuca wyjątkiem. Pulpitu to nie dotyczyło,
    /// bo tam stoi wybierak Avalonii, więc usterka siedziała tylko na telefonie i tylko
    /// przy **ponownej** edycji: przy pierwszej karta zna wpisane 01:00, a 25:00 powstaje
    /// dopiero z wczytania długości z bazy.
    /// </para>
    /// <para>
    /// Zawinięcie zamyka przy okazji obieg. „Od 22:30 do 01:00" zapisuje się jako sto
    /// pięćdziesiąt minut i wraca jako 01:00 — a nie jako 25:00 pokazane jak 01:00, bo
    /// zapis godzin gubi dobę po cichu i jedno od drugiego nie dało się na oko odróżnić.
    /// </para>
    /// <para>
    /// Dla zadania <b>dłuższego niż doba</b> pora końca jest niejednoznaczna z natury:
    /// prawdą jest długość w bazie, a pole godziny zawsze było jej stratnym widokiem
    /// (zob. wczytywanie karty). Zadanie na trzydzieści godzin odczyta się więc z pola
    /// jako sześciogodzinne, gdy ktoś to pole ruszy. To jest cena pokazywania długości
    /// jako godziny i stoi tu świadomie — w zamian za to, że przypadek, który zdarza się
    /// naprawdę, czyli praca przez północ, działa dokładnie.
    /// </para>
    /// </remarks>
    public static TimeSpan WithinDay(TimeSpan moment) =>
        TimeSpan.FromTicks(
            ((moment.Ticks % TimeSpan.TicksPerDay) + TimeSpan.TicksPerDay)
            % TimeSpan.TicksPerDay);

    /// <summary>
    /// Odhaczenie i zdjęcie ptaszka z okna szczegółu. Zostawia ślad, bo zamyka okno
    /// tak samo jak zapis.
    /// </summary>
    /// <remarks>
    /// W obie strony, bo kwadracik pokazuje teraz stan zadania. Kwadracik, który daje
    /// się tylko zaznaczyć, wygląda na zepsuty — i zostawia omyłkowe odhaczenie bez
    /// drogi odwrotu.
    /// </remarks>
    public async Task CompleteAsync()
    {
        if (_id == Guid.Empty)
        {
            Problem = "Nowe zadanie nie da się odhaczyć, zanim powstanie.";
            OnPropertyChanged(nameof(HasProblem));
            return;
        }

        // **Kierunek z wiersza, nie z kwadracika.** Kwadracik przełącza się sam przy
        // kliknięciu i potrafi pokazywać stan, którego w danych nie ma — zob.
        // TaskEditService.ToggleDoneAsync. Pytany o kierunek, odpowiadał wtedy
        // czynnością odwrotną do tej, po którą ktoś sięgnął.
        var done = await edit.ToggleDoneAsync(_id);

        // Wpis po czynności i z jej wyniku, nie przed nią i z widoku: dziennik ma
        // mówić, co się stało, a nie co okno sądziło, że się stanie.
        await log.RecordAsync(
            done == true ? "Zadanie: odhaczenie z okna" : "Zadanie: zdjęcie ptaszka z okna",
            Title);

        if (done is { } state)
        {
            IsDone = state;
        }

        IsOpen = false;
        Saved?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Zadanie do kosza, z okna szczegółu — a przy serii <b>to jedno wystąpienie</b>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Wystąpienie serii przepada samo.</b> Regułę niesie zawsze najnowsze wystąpienie,
    /// więc wyrzucenie go stąd kasowało razem z nim cały rytm — pierwsze wystąpienie serii
    /// wyrzucone z telefonu zabierało serię, zanim zdążyła się zacząć. Menu podręczne na
    /// pulpicie rozróżniało to od dawna dwiema pozycjami; okno szczegółu nie rozróżniało
    /// wcale, a na telefonie <b>jest jedyną drogą</b>.
    /// </para>
    /// <para>
    /// Na wyrzucenie całej serii jest <see cref="DropRhythmAsync"/> — przy rytmie, pod
    /// własną nazwą. Domyślne zostaje to, po co sięga się co tydzień; rzadsze wymaga
    /// przeczytania, bo przyszłych wystąpień nie ma skąd odtworzyć.
    /// </para>
    /// <para>
    /// Na komputerze kasowało się z listy, prawym przyciskiem. Na telefonie nie ma
    /// prawego przycisku ani listy pod ręką — szczegół jest tam całym ekranem — więc
    /// zadania otwartego z kalendarza <b>nie dało się usunąć w ogóle</b>. Jedyną drogą
    /// było wrócić na komputer.
    /// </para>
    /// <para>
    /// <b>Do kosza, nie „usuń".</b> Nazwa mówi prawdę o tym, co się dzieje: zadanie
    /// dostaje nagrobek i zostaje w archiwum, a nie znika z bazy. Dlatego też nie ma
    /// tu pytania „czy na pewno" — pytanie o potwierdzenie przy czynności odwracalnej
    /// uczy odklikiwać pytania, a to psuje te, przy których potwierdzenie ma sens.
    /// </para>
    /// <para>
    /// Udostępnione zabiera ze sobą swoje odbicie w kalendarzu — tym zajmuje się
    /// usługa skrzynki. Zostawione byłoby zaproszeniem na coś, czego już nie ma.
    /// </para>
    /// </remarks>
    public async Task TrashAsync()
    {
        // Pominięcie wystąpienia zapisuje usługa, bo robi się je także z menu
        // podręcznego na liście — dwa wpisy na jedną czynność byłyby szumem.
        if (!IsOccurrence)
        {
            await log.RecordAsync("Zadanie: do kosza z okna", Title);
        }

        if (_id == Guid.Empty)
        {
            // Nowe zadanie nie ma czego wyrzucać; zamknięcie okna robi dokładnie to samo.
            Close();
            return;
        }

        // Wystąpienie serii przepada samo, a rytm schodzi na następnik. Bez tego rozróżnienia
        // jeden przycisk kasował dwie różne rzeczy naraz — i tę drugą zawsze niechcący.
        if (_openedRhythm)
        {
            await edit.SkipOccurrenceAsync(_id);
        }
        else
        {
            await inbox.TrashAsync(_id);
        }

        IsOpen = false;
        Saved?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Koniec całego rytmu: to wystąpienie do kosza i żadnego następnego.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Stoi przy rytmie, nie przy koszu — bo dotyczy rytmu, a nie tego jednego dnia,
    /// i bo tak trafia się tu wyłącznie z otwartą sekcją rytmu przed oczami. Kosz
    /// w stopce znaczy przy serii „ten jeden raz" i ma tak zostać: częstsze zostaje
    /// bliżej, rzadsze wymaga przeczytania.
    /// </para>
    /// <para>
    /// Przeszłe wystąpienia zostają nietknięte — zdarzyły się i historia o tym wie.
    /// Znika wyłącznie to, co miało dopiero powstać.
    /// </para>
    /// </remarks>
    public async Task DropRhythmAsync()
    {
        await log.RecordAsync("Zadanie: usunięcie całego rytmu z okna", Title);

        if (_id == Guid.Empty)
        {
            Close();
            return;
        }

        // Cała seria, nie to jedno wystąpienie. Odkąd wystąpienia stoją w bazie
        // z osobna, kosz na jednym z nich zabiera dokładnie jedno — a ten przycisk
        // obiecuje koniec rytmu. Bez tej drogi obiecywałby coś, czego nie robi.
        if (!await edit.DropSeriesOfTaskAsync(_id))
        {
            await inbox.TrashAsync(_id);
        }

        IsOpen = false;
        Saved?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Koniec serii na tym wystąpieniu: to jedno zostaje, dalszych nie będzie.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Najczęstszy koniec rytmu wygląda właśnie tak: dzisiejsze się odbędzie, a potem
    /// już nie. „Usuń cały rytm" obok zabiera także to jedno — i to jest potrzebne
    /// wtedy, gdy cała seria była pomyłką, a nie wtedy, gdy się po prostu skończyła.
    /// Dwa różne wyniki, więc dwa przyciski; różnią się dokładnie tym, czy wystąpienie,
    /// na które się patrzy, przeżyje.
    /// </para>
    /// <para>
    /// Tę samą rzecz robi „nie powtarza się" na liście rodzajów — tu i w menu podręcznym
    /// pulpitu. Nie jest to trzecie pojęcie, tylko to samo pole, którym rytm się zakłada;
    /// że da się nim rytm także zdjąć, wynika z niego samego. Przycisk istnieje dlatego,
    /// że „nie powtarza się" czyta się jak <b>cecha</b> zadania, a szuka się tu
    /// <b>czynności</b> — i szuka się jej wśród przycisków obok.
    /// </para>
    /// <para>
    /// Okno zostaje otwarte, bo zadanie zostaje. Sekcja rytmu przestawia się od razu na
    /// „nie powtarza się": wynik widać na ekranie, zamiast wierzyć, że coś się stało.
    /// </para>
    /// </remarks>
    public async Task EndRhythmAsync()
    {
        await log.RecordAsync("Zadanie: koniec serii na tym wystąpieniu", Title);

        if (_id == Guid.Empty)
        {
            return;
        }

        await edit.SetRecurrenceAsync(_id, null);

        _loading = true;
        LoadRule(null);
        _loading = false;

        _openedRhythm = false;
        Announce();
        Refresh();

        Saved?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Chwila przypomnienia z dnia i pory. Sam dzień bez pory znaczy rano — ale
    /// **sama pora bez dnia nie znaczy nic**, bo nie wiadomo którego. Wtedy przypomnienia
    /// nie ma, zamiast zgadywać dzisiaj i odezwać się natychmiast.
    /// </summary>
    private DateTimeOffset? ReminderAt()
    {
        if (ReminderDay is not { } day)
        {
            return null;
        }

        var time = ReminderTime ?? new TimeSpan(8, 0, 0);
        return new DateTimeOffset(day.Date.Add(time), clock.Now.Offset);
    }

    /// <summary>
    /// Reguła z tego, co na ekranie, albo <c>null</c> z powodem. Ten sam kod służy
    /// do zapisu i do zdania podsumowującego, więc podsumowanie nie może pokazywać
    /// czegoś innego niż to, co się zapisze.
    /// </summary>
    private RecurrenceRule? BuildRule(out string? problem)
    {
        problem = null;

        if (Rhythm is not { } kind)
        {
            return null;
        }

        var days = Weekdays.None;
        if (Monday) { days |= Weekdays.Monday; }
        if (Tuesday) { days |= Weekdays.Tuesday; }
        if (Wednesday) { days |= Weekdays.Wednesday; }
        if (Thursday) { days |= Weekdays.Thursday; }
        if (Friday) { days |= Weekdays.Friday; }
        if (Saturday) { days |= Weekdays.Saturday; }
        if (Sunday) { days |= Weekdays.Sunday; }

        // Koniec serii: albo dzień, albo liczba pozostałych wystąpień. Nigdy oba naraz —
        // w oknie to jedno pytanie z trzema odpowiedziami, więc pole niewidoczne nie ma
        // prawa dokładać warunku, o którym nikt nie wie.
        // Wybrany koniec bez wpisanej wartości znaczyłby po cichu „bez końca" — czyli
        // coś innego, niż mówi lista nad polem. Puste pole jest brakiem odpowiedzi,
        // a nie odpowiedzią „nieważne".
        if (NeedsOccurrences && Occurrences is null)
        {
            problem = "koniec po tylu wystąpieniach — ale po ilu?";
            return null;
        }

        if (NeedsEndDate && RhythmEnd is null)
        {
            problem = "koniec do dnia — ale do którego?";
            return null;
        }

        // Albo dzień, albo liczba pozostałych wystąpień. Nigdy oba naraz: w oknie to
        // jedno pytanie z trzema odpowiedziami, więc pole niewidoczne nie ma prawa
        // dokładać warunku, o którym nikt nie wie.
        var until = NeedsEndDate ? ToDate(RhythmEnd) : null;
        int? count = NeedsOccurrences && Occurrences is { } left ? (int)Math.Max(1, left) : null;

        // Koniec przed pierwszym wystąpieniem daje rytm, który nie powtórzy się ani razu:
        // reguła zapisze się, a kolejne wystąpienie nie powstanie nigdy i nie będzie
        // wiadomo dlaczego. Lepiej powiedzieć to przy wpisywaniu.
        if (until is { } last && ToDate(DoDate) is { } first && last < first)
        {
            problem = "koniec rytmu wypada przed pierwszym wystąpieniem";
            return null;
        }

        try
        {
            return new RecurrenceRule(
                kind,
                (int)Math.Max(1, Interval),
                days,
                kind == RecurrenceKind.Monthly && DayOfMonth is { } day ? (int)day : null,
                SelectedAnchor?.Value ?? RecurrenceRule.DefaultAnchorFor(kind),
                SelectedMissed?.Value ?? OnMissed.Carry,
                until,
                count,
                _changes,

                // Długość i pora **ruszone w karcie** są decyzją o całej serii: tu
                // odpowiada się na pytanie, czym rzecz jest. Nietknięte zostawiają serię
                // przy swoim — inaczej poprawienie samego tytułu przepisywałoby na rytm
                // wyjątek jednego dnia, zrobiony przeciągnięciem po siatce.
                EstimatedMinutes == _openedMinutes
                    ? _rhythmMinutes ?? (EstimatedMinutes is { } was ? (int)was : null)
                    : EstimatedMinutes is { } length ? (int)length : null,
                DoTime == _openedTime
                    ? _rhythmTime ?? (DoTime is { } stood ? TimeOnly.FromTimeSpan(stood) : null)
                    : DoTime is { } hour ? TimeOnly.FromTimeSpan(hour) : null,

                // Przypomnienie jest cechą rytmu i innej drogi do niego nie ma — zmienia
                // się je wyłącznie tutaj, więc to, co stoi w karcie, jest odpowiedzią
                // całej serii. Bez zapamiętywania, jak przy porze i długości: tamte
                // zmienia także siatka, wyprzedzeń nie zmienia nic poza tym polem.
                SelectedLeads());
        }
        catch (ArgumentException)
        {
            // Jedyny przypadek, jaki może tu wystąpić: rytm tygodniowy bez wskazanego
            // dnia. Komunikat z wyjątku niesie nazwę parametru, więc nie nadaje się
            // na ekran.
            problem = "co tydzień — ale w które dni?";
            return null;
        }
    }

    private static DateTimeOffset? ToOffset(DateOnly? date) =>
        date is { } d ? new DateTimeOffset(d.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero) : null;

    private static DateOnly? ToDate(DateTimeOffset? value) =>
        value is { } v ? DateOnly.FromDateTime(v.Date) : null;

    /// <summary>
    /// Lista wyprzedzeń od nowa: gotowy zestaw plus to, co zadanie ma zapisane,
    /// w kolejności czasu. Zaznaczone jest wyłącznie to, co zadanie naprawdę ma.
    /// </summary>
    private void LoadLeads(IReadOnlyList<int> selected)
    {
        Leads.Clear();

        foreach (var minutes in Presets.Concat(selected).Distinct().OrderBy(m => m))
        {
            Leads.Add(new LeadChoice(minutes) { IsChecked = selected.Contains(minutes) });
        }
    }

    /// <summary>Wyprzedzenie na liście — to, które już tam jest, albo świeżo wstawione.</summary>
    private LeadChoice Append(int minutes)
    {
        if (Leads.FirstOrDefault(w => w.Minutes == minutes) is { } already)
        {
            return already;
        }

        var item = new LeadChoice(minutes);
        Leads.Insert(Leads.Count(w => w.Minutes < minutes), item);
        return item;
    }

    /// <summary>
    /// Dopisanie własnego wyprzedzenia: liczba razy jednostka. Od razu zaznaczone —
    /// nikt nie wpisuje „dwie godziny" po to, żeby zostawić to niewłączone.
    /// </summary>
    [RelayCommand]
    private void AddLead()
    {
        if (CustomLead is not { } count || SelectedLeadUnit is not { } unit)
        {
            return;
        }

        var minutes = (int)Math.Round(count) * unit.Minutes;

        if (minutes < 0)
        {
            return;
        }

        Append(minutes).IsChecked = true;
        Refresh();
    }

    /// <summary>
    /// Wyprzedzenia do zapisu. Zadanie bez godziny zwraca pustą listę, czyli „żadnych":
    /// wyprzedzenie liczy się od godziny, więc zabranie jej zabiera to, od czego liczyło.
    /// Przypomnienie, które zostałoby przy zadaniu bez pory, nie miałoby kiedy się odezwać.
    /// </summary>
    private IReadOnlyList<int> SelectedLeads() =>
        HasTime ? Leads.Where(w => w.IsChecked).Select(w => w.Minutes).ToList() : [];

    private void Refresh()
    {
        OnPropertyChanged(nameof(MoreSummary));
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(HasTime));
        OnPropertyChanged(nameof(IsRepeating));
        OnPropertyChanged(nameof(NeedsInterval));
        OnPropertyChanged(nameof(NeedsWeekdays));
        OnPropertyChanged(nameof(NeedsDayOfMonth));
        OnPropertyChanged(nameof(NeedsOccurrences));
        OnPropertyChanged(nameof(NeedsEndDate));
    }

    partial void OnSelectedRepeatChanged(RepeatChoice? value)
    {
        if (_loading)
        {
            return;
        }

        // Domyślne zaczepienie wynika z rodzaju (spec 5.7), więc zmiana rodzaju ma je
        // przestawić. Zostawione ręcznie ustawione dałoby „co poniedziałek, licząc od
        // wykonania" jako stan domyślny — czyli rytm dryfujący na środy.
        if (value?.Kind is { } kind)
        {
            SelectedAnchor = Anchors.First(a => a.Value == RecurrenceRule.DefaultAnchorFor(kind));
        }

        Refresh();
    }

    partial void OnIntervalChanged(decimal value) => Refresh();

    partial void OnDayOfMonthChanged(decimal? value) => Refresh();

    partial void OnSelectedAnchorChanged(AnchorChoice? value) => Refresh();

    partial void OnSelectedMissedChanged(MissedChoice? value) => Refresh();

    /// <summary>Zaznaczenie pięciu dni roboczych jednym ruchem.</summary>
    /// <remarks>
    /// Najczęstszy zestaw w całym tym polu — „od poniedziałku do piątku" — kosztował
    /// pięć dotknięć małych kwadracików, z których każde da się chybić. Weekend
    /// odznaczany przy okazji, bo „dni robocze" znaczy właśnie tyle: te pięć i nie te dwa.
    /// </remarks>
    [RelayCommand]
    private void Workdays()
    {
        Monday = true;
        Tuesday = true;
        Wednesday = true;
        Thursday = true;
        Friday = true;
        Saturday = false;
        Sunday = false;
    }

    partial void OnSelectedEndChanged(EndChoice? value) => Refresh();

    partial void OnOccurrencesChanged(decimal? value) => Refresh();

    partial void OnRhythmEndChanged(DateTimeOffset? value) => Refresh();

    partial void OnMondayChanged(bool value) => Refresh();

    partial void OnTuesdayChanged(bool value) => Refresh();

    partial void OnWednesdayChanged(bool value) => Refresh();

    partial void OnThursdayChanged(bool value) => Refresh();

    partial void OnFridayChanged(bool value) => Refresh();

    partial void OnSaturdayChanged(bool value) => Refresh();

    partial void OnSundayChanged(bool value) => Refresh();
}
