using System;
namespace LedgerCoreAPI.Exceptions;

//Bad input values or invalid parameters
public class InvalidInputException(string message) : Exception(message);

//SKU or location record does not exist
public class ResourceNotFoundException(string message) :  Exception(message);

//Valid request, but current stock levels cannot fulfill it
public class InsufficientStockException(string message) : Exception(message);