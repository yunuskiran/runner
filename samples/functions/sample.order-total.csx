// Arguments: {"quantity": 6, "price": 12.5}
var quantity = Arguments.GetProperty("quantity").GetInt32();
var price = Arguments.GetProperty("price").GetDecimal();
if (quantity <= 0) throw new ArgumentException("quantity must be positive");
await Log.InfoAsync($"{quantity} pieces at {price}", CancellationToken);
return new { total = quantity * price };
