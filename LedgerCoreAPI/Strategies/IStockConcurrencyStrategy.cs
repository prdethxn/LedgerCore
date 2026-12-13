using LedgerCoreAPI.Data;
using LedgerCoreAPI.DTOs;
using LedgerCoreAPI.Models;
namespace LedgerCoreAPI.Strategies;

//Allow Swapping between Pessimistic & Optimistic concurrency strategies
public interfacre IStockConcurrencyStrategy
{
    string StrategyName { get; }
}