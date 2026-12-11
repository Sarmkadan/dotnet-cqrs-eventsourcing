#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

namespace DotNetCqrsEventSourcing.Tests.Domain;

using DotNetCqrsEventSourcing.Domain.AggregateRoots;
using DotNetCqrsEventSourcing.Domain.Events;
using DotNetCqrsEventSourcing.Shared.Enums;
using DotNetCqrsEventSourcing.Shared.Exceptions;
using FluentAssertions;
using Xunit;

public sealed class AccountAggregateTests
{
    private static Account CreateFreshAccount(string accountNumber = "ACC-001",
        string holder = "Jane Doe", string currency = "USD", decimal initialBalance = 500m)
    {
        var account = new Account();
        account.CreateAccount(accountNumber, holder, currency, initialBalance);
        account.ClearUncommittedEvents();
        return account;
    }

    [Fact]
    public void CreateAccount_ValidParameters_RaisesAccountCreatedEvent()
    {
        var account = new Account();

        account.CreateAccount("ACC-001", "John Smith", "USD", 1000m);

        var events = account.GetUncommittedEvents();
        events.Should().HaveCount(1);
        events[0].Should().BeOfType<AccountCreatedEvent>();

        var created = (AccountCreatedEvent)events[0];
        created.AccountNumber.Should().Be("ACC-001");
        created.AccountHolder.Should().Be("John Smith");
        created.Currency.Should().Be("USD");
        created.InitialBalance.Should().Be(1000m);
    }

    [Fact]
    public void CreateAccount_ValidParameters_SetsAccountPropertiesCorrectly()
    {
        var account = new Account();

        account.CreateAccount("ACC-002", "Alice Brown", "EUR", 250m);

        account.AccountNumber.Should().Be("ACC-002");
        account.AccountHolder.Should().Be("Alice Brown");
        account.Balance.CurrentAmount.Amount.Should().Be(250m);
        account.Status.Should().Be(AggregateStatus.Active);
        account.Version.Should().Be(1);
    }

    [Fact]
    public void CreateAccount_AlreadyCreated_ThrowsDomainException()
    {
        var account = CreateFreshAccount();

        var act = () => account.CreateAccount("ACC-999", "Other Person", "USD", 0m);

        act.Should().Throw<DomainException>()
            .And.Code.Should().Be("ACCOUNT_ALREADY_CREATED");
    }

    [Fact]
    public void CreateAccount_EmptyAccountNumber_ThrowsDomainException()
    {
        var account = new Account();

        var act = () => account.CreateAccount("", "John Smith", "USD", 0m);

        act.Should().Throw<DomainException>()
            .And.Code.Should().Be("INVALID_ACCOUNT_NUMBER");
    }

    [Fact]
    public void CreateAccount_EmptyAccountHolder_ThrowsDomainException()
    {
        var account = new Account();

        var act = () => account.CreateAccount("ACC-001", "   ", "USD", 0m);

        act.Should().Throw<DomainException>()
            .And.Code.Should().Be("INVALID_ACCOUNT_HOLDER");
    }

    [Fact]
    public void Deposit_PositiveAmount_IncreasesBalanceAndRecordsTransaction()
    {
        var account = CreateFreshAccount(initialBalance: 100m);

        account.Deposit(200m, "REF-001");

        account.Balance.CurrentAmount.Amount.Should().Be(300m);
        account.Transactions.Should().HaveCount(1);
        account.Transactions[0].Type.Should().Be(TransactionType.Deposit);
    }

    [Fact]
    public void Deposit_ZeroAmount_ThrowsDomainException()
    {
        var account = CreateFreshAccount();

        var act = () => account.Deposit(0m, "REF-X");

        act.Should().Throw<DomainException>()
            .And.Code.Should().Be("INVALID_AMOUNT");
    }

    [Fact]
    public void Deposit_NegativeAmount_ThrowsDomainException()
    {
        var account = CreateFreshAccount();

        var act = () => account.Deposit(-50m, "REF-X");

        act.Should().Throw<DomainException>()
            .And.Code.Should().Be("INVALID_AMOUNT");
    }

    [Fact]
    public void Deposit_ClosedAccount_ThrowsDomainException()
    {
        var account = CreateFreshAccount();
        account.CloseAccount("Test closure");
        account.ClearUncommittedEvents();

        var act = () => account.Deposit(100m, "REF-X");

        act.Should().Throw<DomainException>()
            .And.Code.Should().Be("INVALID_ACCOUNT_STATUS");
    }

    [Fact]
    public void Withdraw_SufficientFunds_DecreasesBalanceAndRecordsTransaction()
    {
        var account = CreateFreshAccount(initialBalance: 400m);

        account.Withdraw(150m, "REF-002");

        account.Balance.CurrentAmount.Amount.Should().Be(250m);
        account.Transactions.Should().HaveCount(1);
        account.Transactions[0].Type.Should().Be(TransactionType.Withdrawal);
    }

    [Fact]
    public void Withdraw_InsufficientFunds_ThrowsDomainException()
    {
        var account = CreateFreshAccount(initialBalance: 100m);

        var act = () => account.Withdraw(500m, "REF-003");

        act.Should().Throw<DomainException>()
            .And.Code.Should().Be("INSUFFICIENT_FUNDS");
    }

    [Fact]
    public void Withdraw_ZeroAmount_ThrowsDomainException()
    {
        var account = CreateFreshAccount(initialBalance: 100m);

        var act = () => account.Withdraw(0m, "REF-X");

        act.Should().Throw<DomainException>()
            .And.Code.Should().Be("INVALID_AMOUNT");
    }

    [Fact]
    public void CloseAccount_ActiveAccount_SetsStatusToClosedAndRaisesEvent()
    {
        var account = CreateFreshAccount();

        account.CloseAccount("Customer request");

        account.Status.Should().Be(AggregateStatus.Closed);
        account.CloseDate.Should().NotBeNull();

        var events = account.GetUncommittedEvents();
        events.Should().ContainSingle(e => e is AccountClosedEvent);
    }

    [Fact]
    public void CloseAccount_AlreadyClosedAccount_ThrowsDomainException()
    {
        var account = CreateFreshAccount();
        account.CloseAccount("First close");
        account.ClearUncommittedEvents();

        var act = () => account.CloseAccount("Second close");

        act.Should().Throw<DomainException>()
            .And.Code.Should().Be("ACCOUNT_ALREADY_CLOSED");
    }

    [Fact]
    public void LoadFromHistory_RebuildsAccountStateFromEvents()
    {
        var accountId = Guid.NewGuid().ToString();

        var history = new List<DomainEvent>
        {
            new AccountCreatedEvent(accountId, "ACC-100", "Bob Builder", "USD", 0m)
            {
                AggregateVersion = 1
            },
            new MoneyDepositedEvent(accountId, 300m, "INIT", 2)
            {
                AggregateVersion = 2
            },
            new MoneyWithdrawnEvent(accountId, 100m, "ATM", 3)
            {
                AggregateVersion = 3
            }
        };

        var account = new Account(accountId);
        account.LoadFromHistory(history);

        account.AccountNumber.Should().Be("ACC-100");
        account.AccountHolder.Should().Be("Bob Builder");
        account.Balance.CurrentAmount.Amount.Should().Be(200m);
        account.Version.Should().Be(3);
        account.Transactions.Should().HaveCount(2);
        account.GetUncommittedEvents().Should().BeEmpty();
    }

    [Fact]
    public void ClearUncommittedEvents_AfterRaisingEvents_EmptiesQueue()
    {
        var account = new Account();
        account.CreateAccount("ACC-CLEAR", "Test User", "USD", 100m);

        account.GetUncommittedEvents().Should().HaveCount(1);
        account.ClearUncommittedEvents();
        account.GetUncommittedEvents().Should().BeEmpty();
    }

    [Fact]
    public void ReplayEvents_CommandSequence_ReproducesBalanceStatusAndVersion()
    {
        var original = new Account();
        original.CreateAccount("ACC-EUR", "Maria Garcia", "EUR", 100m);
        original.Deposit(50m, "DEP-1");
        original.Deposit(25m, "DEP-2");
        original.Deposit(10m, "DEP-3");
        original.Withdraw(30m, "WD-1");
        original.CloseAccount("Customer request");

        var events = original.GetUncommittedEvents().ToList();

        var replayed = new Account(original.Id).ReplayEvents(events);

        replayed.Balance.Should().Be(original.Balance);
        replayed.Balance.CurrentAmount.Amount.Should().Be(155m);
        replayed.Balance.CurrentAmount.Currency.Should().Be("EUR");
        replayed.Status.Should().Be(original.Status);
        replayed.Status.Should().Be(AggregateStatus.Closed);
        replayed.Version.Should().Be(original.Version);
        replayed.Version.Should().Be(6);
        replayed.CloseDate.Should().Be(original.CloseDate);
        replayed.Transactions.Should().HaveCount(original.Transactions.Count);
        replayed.GetUncommittedEvents().Should().BeEmpty();
    }

    [Fact]
    public void Withdraw_ExactAvailableBalance_SucceedsAndLeavesZero()
    {
        var account = CreateFreshAccount(initialBalance: 100.00m);

        account.Withdraw(100.00m, "REF-ALL");

        account.Balance.CurrentAmount.Amount.Should().Be(0m);
        account.Balance.AvailableAmount.Amount.Should().Be(0m);
    }

    [Fact]
    public void Withdraw_OneCentAboveAvailableBalance_ThrowsInsufficientFundsAndRaisesNoEvent()
    {
        var account = CreateFreshAccount(initialBalance: 100.00m);

        var act = () => account.Withdraw(100.01m, "REF-OVER");

        act.Should().Throw<DomainException>()
            .And.Code.Should().Be("INSUFFICIENT_FUNDS");
        account.Balance.CurrentAmount.Amount.Should().Be(100m);
        account.GetUncommittedEvents().Should().BeEmpty();
    }

    [Fact]
    public void Withdraw_ClosedAccount_ThrowsInvalidAccountStatus()
    {
        var account = CreateFreshAccount(initialBalance: 100m);
        account.CloseAccount("Test closure");
        account.ClearUncommittedEvents();

        var act = () => account.Withdraw(10m, "REF-X");

        act.Should().Throw<DomainException>()
            .And.Code.Should().Be("INVALID_ACCOUNT_STATUS");
    }

    [Fact]
    public void CreateAccount_EurCurrency_SetsBalanceCurrencyToEur()
    {
        var account = new Account();

        account.CreateAccount("ACC-EUR", "Maria Garcia", "EUR", 100m);

        account.Balance.Currency.Should().Be("EUR");
        account.Balance.AvailableAmount.Currency.Should().Be("EUR");
    }

    [Fact]
    public void ReplayEvents_AccountCreatedInEur_RestoresEurNotDefaultUsd()
    {
        var accountId = Guid.NewGuid().ToString();
        var created = new AccountCreatedEvent(accountId, "ACC-EUR", "Maria Garcia", "EUR", 100m)
        {
            AggregateVersion = 1
        };

        var account = new Account(accountId).ReplayEvents(new[] { created });

        account.Balance.Currency.Should().Be("EUR");
        account.Balance.AvailableAmount.Currency.Should().Be("EUR");
        account.Balance.CurrentAmount.Amount.Should().Be(100m);

        account.Deposit(5m, "DEP-EUR");

        account.Balance.CurrentAmount.Currency.Should().Be("EUR");
        account.Balance.CurrentAmount.Amount.Should().Be(105m);
    }

    [Fact]
    public void Version_IncrementsByExactlyOnePerRaisedEvent()
    {
        var account = new Account();
        var commands = new List<Action>
        {
            () => account.CreateAccount("ACC-V", "Version Test", "USD", 10m),
            () => account.Deposit(5m, "DEP-1"),
            () => account.Deposit(5m, "DEP-2"),
            () => account.Withdraw(3m, "WD-1"),
            () => account.CloseAccount("Done")
        };

        long expectedVersion = 0;
        foreach (var command in commands)
        {
            command();
            expectedVersion++;
            account.Version.Should().Be(expectedVersion);
        }

        var events = account.GetUncommittedEvents();
        events.Should().HaveCount(commands.Count);
        events.Select(e => e.AggregateVersion).Should().Equal(1L, 2L, 3L, 4L, 5L);
    }
}
